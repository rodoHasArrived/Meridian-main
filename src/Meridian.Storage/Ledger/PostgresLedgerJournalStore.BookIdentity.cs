using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    /// <summary>
    /// A ledger book's accounting identity — its basis, functional currency, fund profile and
    /// fund-structure scope — is what its retained journals were posted under. Once the book holds
    /// a journal, changing any of them would silently relabel history: a GAAP book's postings would
    /// read as Cash postings, or a USD book's amounts as EUR. Display name, description and the
    /// current accounting-policy version stay editable; a policy revision applies to later postings
    /// while every retained journal keeps the policy version it was posted under.
    /// </summary>
    private async Task EnsureRetainedBookIdentityUnchangedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerBookRecord book,
        CancellationToken ct)
    {
        var existing = await LoadLedgerBookAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        if (existing is null || SameAccountingIdentity(existing, book))
            return;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select exists (
                select 1
                from {Qualified("journal_entries")} je
                join {Qualified("accounting_periods")} p on p.period_id = je.period_id
                where p.ledger_book_id = @ledger_book_id)
            """;
        command.Parameters.AddWithValue("ledger_book_id", book.LedgerBookId);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
        {
            throw new LedgerValidationException(
                $"Ledger book '{existing.DisplayName}' already holds posted journals, so its accounting basis, functional currency " +
                "and fund scope cannot change. Create a separate book for a different basis or entity.");
        }
    }

    internal static bool SameAccountingIdentity(LedgerBookRecord retained, LedgerBookRecord candidate)
        => retained.AccountingBasis == candidate.AccountingBasis
            && string.Equals(retained.BaseCurrency?.Trim(), candidate.BaseCurrency?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(retained.FundProfileId?.Trim(), candidate.FundProfileId?.Trim(), StringComparison.OrdinalIgnoreCase)
            && retained.FundStructureNodeId == candidate.FundStructureNodeId
            && retained.FundStructureNodeKind == candidate.FundStructureNodeKind;
}
