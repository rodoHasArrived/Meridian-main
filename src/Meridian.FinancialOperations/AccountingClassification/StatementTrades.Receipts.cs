using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed record StatementTradeJournal(Guid JournalId, long Sequence, Guid? MutationBatchId)
{
    public TradeCashPart? Component { get; init; }
}
public sealed record StatementTradeLot(Guid LotId, string Name, DateOnly Acquired, decimal Quantity, decimal Basis);
public sealed record StatementTradeReceipt(Guid SecurityId, decimal Cash, decimal Fees, decimal Basis, decimal? NetGain,
    bool FromOrder, bool SelfAttested, string? ReliefMethod, string? PolicyRevision,
    IReadOnlyList<StatementTradeJournal> Journals, IReadOnlyList<StatementTradeLot> Lots)
{
    public string? Symbol { get; init; }

    /// <summary>Keep net statement cash once while recognizing a sync that lists each booked principal and fee.</summary>
    public TradeCashProof Confirmation(ReturnCashObservation row)
    {
        TradeCashPart[] parts = FromOrder ? [.. Journals.Select(j => j.Component).OfType<TradeCashPart>()]
            : Fees > 0m ? [new(row.TransactionId, Cash + Fees, false), new(null!, -Fees, true)]
            : [new(row.TransactionId, Cash, false)];
        return new(row, Symbol!, parts);
    }

    public Guid PrincipalJournalId => Journals.FirstOrDefault(j => j.MutationBatchId.HasValue)?.JournalId ?? Journals[0].JournalId;
}

public sealed partial class StatementTradeLedger
{
    /// <summary>Re-read the original mutation batches, including lots that have since been completely sold.</summary>
    internal async Task VerifyAsync(ClassificationPopulation population, IReadOnlyList<LedgerJournalEntryRecord> posted,
        ILedgerJournalStore store, CancellationToken ct)
    {
        var charges = posted.Where(row => row.PostingKind == LedgerPostingKindDto.Originating &&
            row.AccountingBasis == population.Book.AccountingBasis &&
            row.Entry.Metadata.ActivityType is "execution.trade-commission" or "execution.trade-fee" or "trade-commission")
            .ToLookup(row => row.Entry.Metadata.FillId);
        foreach (var source in population.Transactions.Where(IsTrade))
        {
            if (_issues.ContainsKey(source.EconomicId))
                continue;
            var journals = JournalsFor(source);
            if (journals.Count == 0 || journals.Any(j => _corrected.Contains(j.Entry.JournalEntryId) ||
                    j.RuleId == LedgerStatementTradeMetadata.RuleId && Tag(j, LedgerStatementTradeMetadata.RevisionTag) != source.RevisionId))
                continue;

            try
            {
                var verified = await ReadReceiptAsync(population, source, journals, charges, store, ct).ConfigureAwait(false);
                if (verified is not null)
                {
                    _receipts[source.EconomicId] = verified;
                    continue;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or OverflowException or InvalidDataException or LedgerValidationException)
            {
                // Missing or inconsistent evidence always leaves this trade unresolved.
            }
            _issues[source.EconomicId] = "Reconcile the original trade journals, charges, net gain and lot changes before closing this period.";
        }
    }

    private async Task<StatementTradeReceipt?> ReadReceiptAsync(ClassificationPopulation population,
        AcceptedFinancialTransaction source, IReadOnlyList<LedgerJournalEntryRecord> journals,
        ILookup<Guid?, LedgerJournalEntryRecord> charges, ILedgerJournalStore store, CancellationToken ct)
    {
        var row = source.Record;
        var book = population.Book.LedgerBookId;
        var accountId = population.Subject.FundAccountId;
        var account = accountId.ToString("D");
        var currency = population.Book.BaseCurrency;
        var fromOrder = IsMatched(source);
        var buy = row.Quantity > 0m;
        if (IsReversal(source) || !Supported(row) || StatementTradeCash.Read(row) is not { } terms ||
            !string.Equals(currency, row.Currency, StringComparison.OrdinalIgnoreCase) ||
            journals[0].Entry.Metadata.SecurityId is not { } security || security == Guid.Empty ||
            row.SecurityId.HasValue && row.SecurityId != security)
            return null;

        if (fromOrder && journals.All(j => j.Entry.Metadata.ActivityType == "trade-fill"))
            return BrokerReceipt(population, source, security, terms, journals, charges);

        bool InScope(LedgerJournalEntryRecord journal) =>
            journal.PeriodId == population.Period.PeriodId && journal.AccountingBasis == population.Book.AccountingBasis &&
            journal.Entry.Metadata.FinancialAccountId == account && journal.Entry.Metadata.SecurityId == security &&
            journal.Entry.Metadata.LedgerBook == book.ToString("D") && journal.Entry.Metadata.EffectiveDate == row.TradeDate &&
            journal.Entry.Lines.All(l => l.Account.FinancialAccountId == account && l.Currency is { FxRateToFunctional: 1m } money &&
                money.FunctionalCurrency == currency && money.TransactionCurrency == currency &&
                money.TransactionDebit == l.Debit && money.TransactionCredit == l.Credit) &&
            !_corrected.Contains(journal.Entry.JournalEntryId);

        Guid Identity(int index, string part) =>
            LedgerStatementTradeMetadata.Identity(book, accountId, source.EconomicId, LedgerStatementTradeMetadata.Part(index, part));
        var expected = Enumerable.Range(0, journals.Count).ToDictionary(i => Identity(i, "journal"));
        var receipts = new List<StatementTradeJournal>();
        var methods = new SortedSet<string>(StringComparer.Ordinal);
        var policies = new SortedSet<string>(StringComparer.Ordinal);
        var lots = new List<StatementTradeLot>();
        var cash = 0m;
        var fees = 0m;
        decimal Cash(LedgerJournalEntryRecord journal) =>
            journal.Entry.Lines.Where(l => LedgerCashAccounts.IsCash(l.Account)).Sum(l => l.Debit - l.Credit);
        foreach (var journal in journals.OrderBy(j => j.GlobalSequence))
        {
            var entry = journal.Entry;
            var metadata = entry.Metadata;
            if (!InScope(journal) || !SecurityTradePositionEvidence.TryRead(entry, out var effect, out _) ||
                effect is not { ShortBasisChange: 0, ShortQuantityChange: 0, QuantityUnit: SecurityLotUnitKind.Shares, Multiplier: 1m } ||
                (buy ? effect.LongQuantityChange <= 0m || effect.LongBasisChange <= 0m
                     : effect.LongQuantityChange >= 0m || effect.LongBasisChange >= 0m) ||
                entry.Lines.Where(l => l.Account.SecurityId == security && l.Account.AccountType == LedgerAccountType.Asset)
                    .Sum(l => l.Debit - l.Credit) != effect.LongBasisChange ||
                entry.Lines.Sum(l => l.Debit - l.Credit) != 0m)
                return null;

            Guid batch;
            if (fromOrder)
            {
                if (metadata.ActivityType != SecurityTradeIdentity.FillSource || metadata.FillId is not { } fill ||
                    Tag(journal, "ledgerPosting.scope") is not { Length: > 0 } scope ||
                    entry.JournalEntryId != SecurityTradeIdentity.ForFill(scope, fill, "trade:journal") ||
                    Tag(journal, "externalTransactionId") != fill.ToString("D"))
                    return null;
                var payments = charges[fill].OrderBy(c => c.GlobalSequence).ToArray();
                if (!CompleteCharges(journal, payments, scope, fill, InScope, Cash))
                    return null;
                foreach (var payment in payments)
                {
                    fees -= Cash(payment);
                    if (row.SettlementDate is { } settlement)
                        _charges.Add((settlement, -Cash(payment)));
                    receipts.Add(ExecutionJournal(payment, null, Cash(payment), charge: true));
                }
                batch = SecurityTradeIdentity.ForFill(scope, fill, "trade:batch");
            }
            else
            {
                if (!expected.TryGetValue(entry.JournalEntryId, out var index) ||
                    metadata.ActivityType != LedgerStatementTradeMetadata.ActivityType ||
                    journal.RuleId != LedgerStatementTradeMetadata.RuleId ||
                    Tag(journal, LedgerStatementTradeMetadata.RevisionTag) != source.RevisionId ||
                    Tag(journal, LedgerStatementTradeMetadata.SideTag) != (buy ? LedgerStatementTradeMetadata.Buy : LedgerStatementTradeMetadata.Sell) ||
                    Number(journal, LedgerStatementTradeMetadata.QuantityTag) != Math.Abs(effect.LongQuantityChange) ||
                    Number(journal, LedgerStatementTradeMetadata.PriceTag) != row.Price ||
                    Number(journal, LedgerStatementTradeMetadata.FeesTag) != terms.Fees)
                    return null;
                batch = Identity(index, "batch");
            }

            if (await store.GetAtomicTaxLotPostingAsync(batch, ct).ConfigureAwait(false) is not { } result ||
                result.MutationBatchId != batch || result.Journal.Entry.JournalEntryId != entry.JournalEntryId ||
                result.Journal.GlobalSequence != journal.GlobalSequence ||
                !Consistent(result, effect, book, account, security, currency))
                return null;
            if (result.ReliefMethod is { } method)
                methods.Add(method);
            if (result.PolicyRevision is { } policy)
                policies.Add(policy);
            receipts.Add(fromOrder ? ExecutionJournal(journal, batch, Cash(journal), charge: false)
                : new(entry.JournalEntryId, journal.GlobalSequence, batch));
            lots.AddRange(result.Mutations.Where(m => m.MutationKind == result.MutationKind).OrderBy(m => m.SelectionOrdinal)
                .Select(m => new StatementTradeLot(m.TaxLotRecordId, m.LotId, m.LotAfter.AcquiredDate, Math.Abs(m.QuantityDelta), m.CostBasis)));
            cash += Cash(journal);
        }

        // A statement journal already includes costs. Execution posts its costs separately.
        cash -= fees;
        var basis = lots.Sum(l => l.Basis);
        var gain = buy ? null : StatementTradeRules.Gain(cash, basis, row.ReportedRealizedGain);
        if (cash != (buy ? -terms.Net : terms.Net) || fromOrder && fees != terms.Fees ||
            lots.Sum(l => l.Quantity) != Math.Abs(row.Quantity) || (!buy && gain is null) ||
            (buy && basis != terms.Net - fees) || receipts.DistinctBy(j => j.JournalId).Count() != receipts.Count)
            return null;
        return new(security, cash, terms.Fees, basis, gain, fromOrder,
            journals.Any(j => LedgerStatementTradeMetadata.IsSelfAttested(j.Entry.Metadata)),
            methods.Count == 0 ? null : string.Join(", ", methods),
            policies.Count == 0 ? null : string.Join(", ", policies), [.. receipts.OrderBy(j => j.Sequence)], lots)
        { Symbol = journals[0].Entry.Metadata.Symbol };
    }

    private static StatementTradeJournal ExecutionJournal(LedgerJournalEntryRecord record, Guid? batch, decimal cash, bool charge)
    {
        var meta = record.Entry.Metadata;
        var reference = charge
            ? meta.ActivityType == "execution.trade-fee" ? Tag(record, "externalTransactionId") : null
            : Tag(record, "brokerActivityId")?.Trim() is { Length: > 0 } activity ? activity : meta.FillId?.ToString("D");
        return new(record.Entry.JournalEntryId, record.GlobalSequence, batch)
        { Component = new TradeCashPart(reference!, cash, charge) };
    }

    private static decimal? Number(LedgerJournalEntryRecord journal, string key)
        => decimal.TryParse(Tag(journal, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool Consistent(AtomicTaxLotJournalResult result, SecurityTradePositionEffect effect, Guid book,
        string account, Guid security, string currency) =>
        result.MutationKind == (effect.LongQuantityChange > 0 ? AtomicTaxLotMutationKind.Acquisition : AtomicTaxLotMutationKind.Disposal) &&
        result.Mutations.Sum(m => m.QuantityDelta) == effect.LongQuantityChange &&
        result.Mutations.Where(m => m.MutationKind == result.MutationKind).Sum(m => m.CostBasis) == Math.Abs(effect.LongBasisChange) &&
        result.Mutations.All(m => (m.MutationKind == result.MutationKind ||
            m.MutationKind == AtomicTaxLotMutationKind.BasisRedistribution && result.ReliefMethod == "AverageCost" && m.QuantityDelta == 0m) &&
            m.MutationBatchId == result.MutationBatchId && m.JournalEntryId == result.Journal.Entry.JournalEntryId &&
            m.TaxLotRecordId == m.LotAfter.TaxLotRecordId && m.QuantityAfter == m.LotAfter.OpenQuantity &&
            m.QuantityBefore + m.QuantityDelta == m.QuantityAfter && m.QuantityAfter >= 0m &&
            m.LotAfter.SecurityId == security && m.LotAfter.Currency == currency && m.LotAfter.LedgerBookId == book &&
            m.LotAfter.Account.FinancialAccountId == account);

    private static bool CompleteCharges(LedgerJournalEntryRecord journal, LedgerJournalEntryRecord[] payments,
        string scope, Guid fill, Func<LedgerJournalEntryRecord, bool> inScope, Func<LedgerJournalEntryRecord, decimal> cash)
    {
        foreach (var payment in payments)
        {
            var component = payment.Entry.Metadata.ActivityType switch
            {
                "execution.trade-commission" => "commission",
                "execution.trade-fee" when Tag(payment, "externalTransactionId") is { Length: > 0 } id => $"fee:{id}",
                _ => null
            };
            if (component is null || !inScope(payment) || Tag(payment, "ledgerPosting.scope") != scope ||
                payment.Entry.JournalEntryId != SecurityTradeIdentity.ForFill(scope, fill, $"{component}:journal") ||
                payment.Entry.Lines.Count != 2 || cash(payment) >= 0m ||
                !payment.Entry.Lines.Any(l => l.Account.AccountType == LedgerAccountType.Expense && l.Debit == -cash(payment)))
                return false;
        }
        return Tag(journal, SecurityTradeIdentity.ChargeTag) == SecurityTradeIdentity.ChargeFingerprint(
            payments.Select(c => (c.Entry.JournalEntryId, c.Entry.Metadata.ActivityType!, -cash(c))));
    }
}
