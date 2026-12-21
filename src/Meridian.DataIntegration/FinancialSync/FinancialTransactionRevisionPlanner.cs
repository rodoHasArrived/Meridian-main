using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Core.ReferenceData;

namespace Meridian.DataIntegration.FinancialSync;

public sealed record FinancialRevisionPlan(IReadOnlyList<FinancialTransactionRevision> Revisions,
    IReadOnlyList<FinancialImportIssue> Issues, FinancialImportCounts Counts);

/// <summary>Plans the entire selected attempt. Page order cannot decide identity or resolve a conflicting change.</summary>
public static class FinancialTransactionRevisionPlanner
{
    public static FinancialRevisionPlan Plan(FinancialSyncRequest request, IReadOnlyList<FinancialObservation> rows,
        IReadOnlyList<FinancialTransactionRevision> current, IReadOnlySet<int>? exclusions = null)
    {
        var accounts = request.Accounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
        var prior = current.ToDictionary(r => r.SourceKey, StringComparer.Ordinal);
        var issues = new List<FinancialImportIssue>();
        var changes = new List<FinancialTransactionRevision>();
        var unique = new Dictionary<string, (int Ordinal, FinancialObservation Row, FinancialAccountBinding Account)>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        int duplicates = 0, excluded = 0, accepted = 0, pending = 0, removed = 0, posted = 0;
        void Reject(int i, string code, Guid? account = null) => issues.Add(new(Guid.NewGuid(), i, account, code, true));

        for (var index = 0; index < rows.Count; index++)
        {
            var ordinal = index + 1;
            var row = rows[index];
            if (row.IssueCode is not null || string.IsNullOrWhiteSpace(row.ExternalAccountId) || string.IsNullOrWhiteSpace(row.TransactionId))
            {
                Reject(ordinal, row.IssueCode ?? "missing-identity", accounts.GetValueOrDefault(row.ExternalAccountId ?? "")?.AccountId);
                continue;
            }
            if (!accounts.TryGetValue(row.ExternalAccountId, out var account))
            {
                Reject(ordinal, "unmapped-account");
                continue;
            }
            var key = request.Scope.SourceKey(row.ExternalAccountId, row.TransactionId);
            if (exclusions?.Contains(ordinal) == true)
            {
                if (row.Operation != FinancialOperation.Removed || prior.ContainsKey(key) || row.ProviderAmount is not null)
                    throw new InvalidDataException("Only an unknown, amount-free removal can be excluded.");
                excluded++;
                continue;
            }
            if (prior.TryGetValue(key, out var existing) && existing.AccountId != account.AccountId)
            {
                Reject(ordinal, "changed-account", account.AccountId);
                continue;
            }
            if (row.Operation != FinancialOperation.Removed)
            {
                if (row.Operation is not (FinancialOperation.Added or FinancialOperation.Modified) ||
                    row.Pending is null || row.BookingDate is null || row.BookingDate == DateOnly.MinValue ||
                    row.ProviderAmount is not decimal amount || !BankStatementLineDto.CanRetainAmount(amount))
                {
                    Reject(ordinal, "invalid-financial-record", account.AccountId);
                    continue;
                }
                if (!CurrencyCodeCatalog.IsRecognized(row.Currency) || row.Currency != account.Currency)
                {
                    Reject(ordinal, "unsupported-currency", account.AccountId);
                    continue;
                }
            }

            if (unique.TryGetValue(key, out var seen))
            {
                if (Equivalent(row, seen.Row))
                    duplicates++;
                else
                {
                    conflicts.Add(key);
                    Reject(ordinal, "conflicting-source", account.AccountId);
                }
                continue;
            }
            unique.Add(key, (ordinal, row, account));
        }

        var retainedSuccessors = current.Where(r => r.Observation.IsPosted && !string.IsNullOrWhiteSpace(r.Observation.PendingTransactionId))
            .ToLookup(r => request.Scope.SourceKey(r.Observation.ExternalAccountId, r.Observation.PendingTransactionId!));
        var replacements = unique.Values.Where(r => r.Row.IsPosted && !string.IsNullOrWhiteSpace(r.Row.PendingTransactionId))
            .ToLookup(r => request.Scope.SourceKey(r.Row.ExternalAccountId, r.Row.PendingTransactionId!));
        foreach (var (key, (ordinal, row, account)) in unique.OrderBy(e => e.Value.Ordinal))
        {
            var before = prior.GetValueOrDefault(key);
            if (conflicts.Contains(key))
            {
                Reject(ordinal, "conflicting-source", account.AccountId);
                continue;
            }
            if (row.Pending == true && (retainedSuccessors.Contains(key) || before?.Observation.Operation == FinancialOperation.Superseded))
            {
                Reject(ordinal, "superseded-pending", account.AccountId);
                continue;
            }
            if (before is not null && (Equivalent(before.Observation, row) ||
                (row.Operation == FinancialOperation.Removed && before.Observation.Operation == FinancialOperation.Superseded)))
            {
                duplicates++;
                continue;
            }
            if (row.Operation == FinancialOperation.Removed && before is null)
            {
                Reject(ordinal, "unknown-removal", account.AccountId);
                continue;
            }
            if (row.IsPosted && !string.IsNullOrWhiteSpace(row.PendingTransactionId))
            {
                var predecessor = request.Scope.SourceKey(row.ExternalAccountId, row.PendingTransactionId);
                var old = prior.GetValueOrDefault(predecessor);
                var observed = unique.GetValueOrDefault(predecessor).Row;
                var alreadyLinked = before?.Observation.PendingTransactionId == row.PendingTransactionId;
                if (predecessor == key || replacements[predecessor].Count() != 1 ||
                    retainedSuccessors[predecessor].Any(r => r.SourceKey != key) ||
                    (observed?.IsPosted == true || old?.Observation.IsPosted == true) ||
                    (!alreadyLinked && old?.Observation.Pending != true && observed?.Pending != true) ||
                    (old is not null && old.AccountId != account.AccountId))
                {
                    Reject(ordinal, "ambiguous-pending-link", account.AccountId);
                    continue;
                }
                if (old?.Observation.Pending == true && (observed is null || Equivalent(old.Observation, observed)))
                {
                    var superseded = new FinancialObservation(row.ExternalAccountId, row.PendingTransactionId, FinancialOperation.Superseded);
                    changes.Add(new(predecessor, account.AccountId, old.Revision + 1, superseded, old.LineId,
                        old.Observation.BookingDate, ordinal));
                }
            }
            var lineId = before?.LineId ?? new Guid(Convert.FromHexString(key)[..16]);
            var next = new FinancialTransactionRevision(key, account.AccountId, (before?.Revision ?? 0) + 1, row,
                lineId, before?.Observation.BookingDate, ordinal);
            changes.Add(next);
            if (row.Pending == true && replacements.Contains(key))
                changes.Add(next with
                {
                    Revision = next.Revision + 1,
                    Observation = new(row.ExternalAccountId,
                    row.TransactionId, FinancialOperation.Superseded),
                    PreviousDate = row.BookingDate
                });
            accepted++;
            if (row.Pending == true)
                pending++;
            if (row.IsPosted)
                posted++;
            if (row.Operation == FinancialOperation.Removed)
                removed++;
        }
        return new(changes, issues, new(rows.Count, accepted, duplicates, issues.Count, excluded, pending, removed, posted));
    }

    private static bool Equivalent(FinancialObservation left, FinancialObservation right) =>
        left == right || (left.Operation is FinancialOperation.Added or FinancialOperation.Modified &&
        right.Operation is FinancialOperation.Added or FinancialOperation.Modified && left with { Operation = right.Operation } == right);
}
