using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    private static bool IsStatementTrade(LedgerJournalEntryWrite write) =>
        write.RuleId == LedgerStatementTradeMetadata.RuleId ||
        write.Entry.Metadata.ActivityType == LedgerStatementTradeMetadata.ActivityType ||
        write.Entry.Metadata.Tags?.ContainsKey(LedgerStatementTradeMetadata.EventTag) == true;

    private static void ValidateStatementTradeIdentity(AtomicTaxLotJournalCommand command)
    {
        var write = command.Journal;
        if (!IsStatementTrade(write) || write.PostingKind != LedgerPostingKindDto.Originating)
            return;

        var meta = write.Entry.Metadata;
        var source = meta.Tags?.GetValueOrDefault(LedgerStatementTradeMetadata.EventTag);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(meta.Tags?.GetValueOrDefault(LedgerStatementTradeMetadata.RevisionTag)) ||
            meta.ActivityType != LedgerStatementTradeMetadata.ActivityType || write.RuleId != LedgerStatementTradeMetadata.RuleId ||
            write.LedgerBookId != command.LedgerBookId || !Guid.TryParse(meta.FinancialAccountId, out var account) ||
            meta.SecurityId is null || command.Direction != Meridian.Contracts.Accounting.Lots.OpenLotDirection.Long ||
            command.MutationKind is not (AtomicTaxLotMutationKind.Acquisition or AtomicTaxLotMutationKind.Disposal))
            throw new LedgerValidationException("The statement trade requires its book, account, security and accepted revision.");

        Guid Key(int index, string part) => LedgerStatementTradeMetadata.Identity(command.LedgerBookId, account, source,
            LedgerStatementTradeMetadata.Part(index, part));
        var count = command.MutationKind == AtomicTaxLotMutationKind.Acquisition ? MaximumPurchaseLots : 1;
        if (!Enumerable.Range(0, count).Any(i => Key(i, "batch") == command.MutationBatchId &&
                Key(i, "journal") == write.Entry.JournalEntryId && Key(i, "source") == command.SourceEventId))
            throw new LedgerValidationException("The statement trade, journal and lot batch must identify the same accepted activity.");
    }

    /// <summary>
    /// Recheck the account under the shared audit lock after resolving exact replay. A fill
    /// and a statement may each have passed their preview before either had committed.
    /// </summary>
    private async Task ValidateTradeRecognitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerAccountingPeriod period, LedgerJournalEntryWrite write, CancellationToken ct)
    {
        if (write.PostingKind != LedgerPostingKindDto.Originating || period.LedgerBookId is not { } book)
            return;
        var entry = write.Entry;
        var meta = entry.Metadata;
        var statement = IsStatementTrade(write);
        var order = IsOrder(meta);
        var charge = IsExecutionCharge(meta);
        var payment = SeparateCommission(entry);
        if (!statement && !order && !charge && payment is null)
            return;
        if ((meta.FinancialAccountId ?? payment?.Account.FinancialAccountId ??
            entry.Lines.Select(l => l.Account.FinancialAccountId).FirstOrDefault(id => id is { Length: > 0 }))
            is not { Length: > 0 } account)
            return;

        var query = new LedgerJournalEntryQuery(LedgerBookId: book) { FinancialAccountIds = [account] };
        await foreach (var prior in ReadMatchingJournalsAsync(connection, transaction, query, null,
                           ResolveCallerTenant(), ct, command => RestrictCandidates(command, meta, statement, order)).ConfigureAwait(false))
        {
            if (prior.AccountingBasis != write.AccountingBasis || prior.PostingKind != LedgerPostingKindDto.Originating)
                continue;
            var other = prior.Entry.Metadata;
            var wasStatement = prior.RuleId == LedgerStatementTradeMetadata.RuleId;
            if (order && wasStatement || statement && IsOrder(other))
            {
                if (SameInstrument(meta, other))
                    throw new LedgerValidationException("An order fill and a statement trade cannot maintain separate lots for the same security in this account.");
                var external = (statement ? meta : other).Tags?.GetValueOrDefault("externalTransactionId")?.Trim();
                if (!string.IsNullOrEmpty(external) && SecurityTradeIdentity.OrderReferences(order ? meta : other)
                        .Contains(external, StringComparer.OrdinalIgnoreCase))
                    throw new LedgerValidationException("The order and the statement identify the same broker transaction on different securities.");
            }
            if (statement && wasStatement &&
                meta.Tags?.GetValueOrDefault("externalTransactionId") is { Length: > 0 } id &&
                string.Equals(id.Trim(), other.Tags?.GetValueOrDefault("externalTransactionId")?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                meta.Tags?.GetValueOrDefault(LedgerStatementTradeMetadata.EventTag) != other.Tags?.GetValueOrDefault(LedgerStatementTradeMetadata.EventTag))
                throw new LedgerValidationException("Another statement trade already records this broker transaction.");
            if (payment is not null && Includes(prior.Entry, payment.Debit, meta.EffectiveDate) ||
                (statement || order || charge) && SeparateCommission(prior.Entry) is { } priorPayment &&
                priorPayment.Account.FinancialAccountId == account && Includes(entry, priorPayment.Debit, other.EffectiveDate))
                throw new LedgerValidationException("A trade and a separate commission may include the same charge. Reconcile before posting.");
        }
    }

    // Limit hydration under the audit lock. The managed checks above still decide
    // every conflict, including one external reference used on different instruments.
    private static void RestrictCandidates(NpgsqlCommand command, JournalEntryMetadata meta, bool statement, bool order)
    {
        var days = new[] { meta.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            meta.Tags?.GetValueOrDefault("settlementDate") }.OfType<string>().Distinct().ToArray();
        command.Parameters.AddWithValue("charge_days", days);
        command.CommandText += """
             and (je_filter.metadata ->> 'effectiveDate' = any(@charge_days)
                  or je_filter.metadata -> 'tags' ->> 'settlementDate' = any(@charge_days)
            """;
        if (statement || order)
        {
            // Keep a broad candidate set for missing and legacy identities. A symbol may
            // still match when a security ID is absent, including after a ticker change.
            command.CommandText += """
                  or je_filter.rule_id = @candidate_rule
                  or (@posting_statement and (je_filter.metadata ->> 'activityType' is null
                      or lower(je_filter.metadata ->> 'activityType') in ('trade-fill', 'execution.trade-fill')))
                """;
            command.Parameters.AddWithValue("candidate_rule", LedgerStatementTradeMetadata.RuleId);
            command.Parameters.AddWithValue("posting_statement", statement);
        }
        command.CommandText += ")";
    }

    private static bool IsOrder(JournalEntryMetadata meta) =>
        string.Equals(meta.ActivityType, "trade-fill", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(meta.ActivityType, SecurityTradeIdentity.FillSource, StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutionCharge(JournalEntryMetadata meta) =>
        meta.ActivityType is "trade-commission" or "execution.trade-commission" or "execution.trade-fee";

    private static bool SameInstrument(JournalEntryMetadata a, JournalEntryMetadata b) =>
        a.SecurityId is { } left && b.SecurityId is { } right ? left == right :
        !string.IsNullOrWhiteSpace(a.Symbol) && string.Equals(a.Symbol.Trim(), b.Symbol?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static LedgerEntry? SeparateCommission(JournalEntry entry) =>
        !IsExecutionCharge(entry.Metadata) && entry.Metadata.EvidenceReferences.Any(e => e.SubjectType == "FinancialTransaction")
            ? entry.Lines.FirstOrDefault(line => line.Debit > 0m && line.Account.FinancialAccountId is { } account &&
                (line.Account == LedgerAccounts.CommissionExpenseFor(account) || line.Account == LedgerAccounts.CommissionPayableFor(account)))
            : null;

    private static bool Includes(JournalEntry entry, decimal charge, DateOnly? date)
    {
        var meta = entry.Metadata;
        if (meta.EffectiveDate is not { } traded || date is null)
            return false;
        var tags = meta.Tags;
        DateOnly? settled = DateOnly.TryParseExact(tags?.GetValueOrDefault("settlementDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var settlement) ? settlement : null;
        if (!StatementTradeRules.CommissionDate(traded, settled, date.Value))
            return false;
        if (IsExecutionCharge(meta))
            return entry.Lines.Any(l => l.Debit == charge);
        var value = tags?.GetValueOrDefault(LedgerStatementTradeMetadata.FeesTag) ??
            tags?.GetValueOrDefault("tradeFill.charges") ?? tags?.GetValueOrDefault("tradeFill.commission");
        return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fee) && fee == charge;
    }
}
