using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed partial class StatementAccountingWorkflowTests
{
    // The existing close and exclusion cases need a real, balanced position effect
    // and an independently retrievable lot receipt, including on the order path.
    private static LedgerJournalEntryRecord VerifiedPurchase(Fixture fixture, AcceptedFinancialTransaction source, bool fromOrder)
    {
        var book = Subject.LedgerBookId;
        var account = Subject.FundAccountId.ToString("D");
        var security = Guid.NewGuid();
        var date = source.Record.TradeDate;
        var at = new DateTimeOffset(date, new TimeOnly(15, 0), TimeSpan.Zero);
        var fill = Guid.NewGuid();
        const string scope = "synthetic-execution";
        Guid Id(string part) => fromOrder
            ? SecurityTradeIdentity.ForFill(scope, fill, $"trade:{part}")
            : LedgerStatementTradeMetadata.Identity(book, Subject.FundAccountId, source.EconomicId, part);
        var tags = new Dictionary<string, string>
        {
            [LedgerStatementTradeMetadata.SideTag] = LedgerStatementTradeMetadata.Buy,
            [LedgerStatementTradeMetadata.QuantityTag] = "5",
            [LedgerStatementTradeMetadata.PriceTag] = "10"
        };
        if (fromOrder)
        {
            tags["externalTransactionId"] = fill.ToString("D");
            tags["ledgerPosting.scope"] = scope;
            tags["tradeFill.charges"] = "0";
            tags[SecurityTradeIdentity.ChargeTag] = SecurityTradeIdentity.ChargeFingerprint([]);
        }
        else
        {
            tags[LedgerStatementTradeMetadata.EventTag] = source.EconomicId;
            tags[LedgerStatementTradeMetadata.RevisionTag] = source.RevisionId;
            tags[LedgerStatementTradeMetadata.FeesTag] = "0";
            tags[LedgerStatementTradeMetadata.AttestationTag] = LedgerStatementTradeMetadata.SeparateUsers;
        }
        var metadata = SecurityTradePositionEvidence.WithPostings(new JournalEntryMetadata(
            ActivityType: fromOrder ? SecurityTradeIdentity.FillSource : LedgerStatementTradeMetadata.ActivityType,
            LedgerBook: book.ToString("D"), SecurityId: security, EffectiveDate: date, Symbol: "ABC", Tags: tags,
            FinancialAccountId: account, FillId: fromOrder ? fill : null),
            [new SecurityTradePosting(SecurityTradePostingKind.OpenLong, 5m, 50m)], SecurityLotUnitKind.Shares, 1m);
        var journal = Id("journal");
        var carrying = LedgerAccounts.Securities(LedgerSecurityKey.Resolved(security, "ABC"), account);
        LedgerEntry Line(LedgerAccount target, decimal debit, decimal credit) => new(Guid.NewGuid(), journal, at,
            target, debit, credit, "Trade", null, new LedgerEntryCurrency("USD", "USD", debit, credit, 1m));
        var entry = new JournalEntry(journal, at, "Trade", [Line(carrying, 50m, 0m), Line(LedgerAccounts.CashFor(account), 0m, 50m)], metadata);
        var record = new LedgerJournalEntryRecord(entry, book, Period, null, null, 1, at, RuleId: metadata.ActivityType);
        var batch = Id("batch");
        var lot = new LedgerTaxLotRecord(Guid.NewGuid(), book, carrying, "purchase", date, 5m, 5m, 10m, "USD", at, at,
            journal, Version: 1, OriginatingMutationBatchId: batch, LastMutationBatchId: batch, SecurityId: security);
        const AtomicTaxLotMutationKind kind = AtomicTaxLotMutationKind.Acquisition;
        var mutation = new LedgerTaxLotMutationRecord(Guid.NewGuid(), batch, kind, lot.TaxLotRecordId, lot.LotId, 0,
            0m, 5m, 5m, 10m, 50m, 0, 1, "synthetic", journal, Id("source"), [], at, null, lot, SecurityId: security);
        fixture.Ledger.GetAtomicTaxLotPostingAsync(batch, Arg.Any<CancellationToken>())
            .Returns(new AtomicTaxLotJournalResult(batch, kind, "purchase", false, record, [lot], [mutation], []));
        return record;
    }
}
