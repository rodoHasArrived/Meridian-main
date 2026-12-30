using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed partial class StatementTradeLedger
{
    /// <summary>
    /// The broker's FIFO book owns these lots. Require the immutable per-fill evidence
    /// and the actual principal and commission journals. No ledger lot IDs are invented.
    /// </summary>
    private StatementTradeReceipt? BrokerReceipt(ClassificationPopulation population, AcceptedFinancialTransaction source,
        Guid security, StatementTradeCash terms, IReadOnlyList<LedgerJournalEntryRecord> journals,
        ILookup<Guid?, LedgerJournalEntryRecord> charges)
    {
        var row = source.Record;
        var account = population.Subject.FundAccountId.ToString("D");
        var book = population.Subject.LedgerBookId.ToString("D");
        var currency = population.Book.BaseCurrency;
        var buy = row.Quantity > 0m;
        var references = new List<StatementTradeJournal>();
        var cash = 0m;
        var basis = 0m;
        var quantity = 0m;
        var fees = 0m;

        foreach (var journal in journals.OrderBy(j => j.GlobalSequence))
        {
            var entry = journal.Entry;
            var common = entry.Metadata;
            var scope = Tag(journal, "ledgerPosting.scope");
            if (string.IsNullOrWhiteSpace(scope) || common.FillId is not { } fill || fill == Guid.Empty ||
                Tag(journal, "tradeFill.accountingEvidenceVersion") != "1" ||
                !SecurityTradePositionEvidence.TryRead(entry, out var effect, out _) ||
                effect is not { ShortQuantityChange: 0, ShortBasisChange: 0, QuantityUnit: SecurityLotUnitKind.Shares, Multiplier: 1m } ||
                (buy ? effect.LongQuantityChange <= 0m : effect.LongQuantityChange >= 0m) ||
                entry.Lines.Where(l => l.Account.SecurityId == security && l.Account.AccountType == LedgerAccountType.Asset)
                    .Sum(l => l.Debit - l.Credit) != effect.LongBasisChange ||
                Number(journal, "tradeFill.commission") is not { } fee || fee < 0m ||
                Number(journal, LedgerStatementTradeMetadata.PriceTag) is not { } price ||
                !AgreesWithBrokerEvidence(journal, effect, price, account))
                return null;

            bool Eligible(LedgerJournalEntryRecord record, string activity)
            {
                var item = record.Entry;
                var metadata = item.Metadata;
                return metadata.ActivityType == activity && item.JournalEntryId == SecurityTradeIdentity.ForBroker(scope, fill, activity, "journal") &&
                    item.IsBalanced && !_corrected.Contains(item.JournalEntryId) && item.Timestamp == entry.Timestamp &&
                    metadata.FinancialAccountId == account && metadata.LedgerBook == book && metadata.SecurityId == security &&
                    record.PeriodId == population.Period.PeriodId && metadata.EffectiveDate == DateOnly.FromDateTime(entry.Timestamp.UtcDateTime) &&
                    Tag(record, "ledgerPosting.scope") == scope &&
                    item.Lines.All(l => l.Account.FinancialAccountId == account &&
                        l.Currency is { FxRateToFunctional: 1m } money && money.TransactionCurrency == currency &&
                        money.FunctionalCurrency == currency && money.TransactionDebit == l.Debit && money.TransactionCredit == l.Credit);
            }

            var principal = StatementTradeRules.BrokerGross(effect.LongQuantityChange, price) * Math.Sign(effect.LongQuantityChange);
            if (!Eligible(journal, "trade-fill") || entry.Lines.Where(l => LedgerCashAccounts.IsCash(l.Account))
                    .Sum(l => l.Debit - l.Credit) != -principal)
                return null;
            references.Add(ExecutionJournal(journal, null, -principal, charge: false));
            var payments = charges[fill].ToArray();
            if (fee == 0m && payments.Length != 0 || fee > 0m && (payments.Length != 1 || !Eligible(payments[0], "trade-commission") ||
                payments[0].Entry.Lines.Count != 2 || !payments[0].Entry.Lines.Any(l => LedgerCashAccounts.IsCash(l.Account) && l.Credit == fee) ||
                !payments[0].Entry.Lines.Any(l => l.Account == LedgerAccounts.CommissionExpenseFor(account) && l.Debit == fee)))
                return null;
            if (payments.Length > 0)
                references.Add(ExecutionJournal(payments[0], null, -fee, charge: true));
            cash -= principal + fee;
            fees += fee;
            basis += Math.Abs(effect.LongBasisChange);
            quantity += effect.LongQuantityChange;
        }

        var gain = buy ? null : StatementTradeRules.Gain(cash, basis, row.ReportedRealizedGain);
        if (quantity != row.Quantity || fees != terms.Fees || cash != (buy ? -terms.Net : terms.Net) ||
            (buy ? basis + fees != terms.Net : gain is null))
            return null;
        return new(security, cash, fees, basis, gain, true, false, buy ? null : "Fifo", null, references, [])
        { Symbol = journals[0].Entry.Metadata.Symbol };
    }

    private static bool AgreesWithBrokerEvidence(LedgerJournalEntryRecord journal, SecurityTradePositionEffect effect,
        decimal price, string account)
    {
        if (Tag(journal, "tradeFill.accountingEvidence.v1") is not { Length: > 0 } source)
            return false;
        TradeFillAccountingEvidence? evidence;
        try
        {
            evidence = JsonSerializer.Deserialize(source, StatementFillJsonContext.Default.TradeFillAccountingEvidence);
        }
        catch (JsonException)
        {
            return false;
        }

        if (evidence is not
            {
                QuantityUnit: SecurityLotUnitKind.Shares, LotMultiplier: 1m, Fees: 0m, SlippageCost: 0m,
                ShortCollateralHeld: 0m, ShortCollateralReleased: 0m, SettlesVariationMargin: false, VariationMarginPnl: 0m,
                AccruedInterest: 0m, AccruedInterestRelieved: 0m
            } ||
            !string.Equals(evidence.FinancialAccountId, account, StringComparison.OrdinalIgnoreCase) ||
            Tag(journal, "tradeFill.accountingEvidence") != SecurityTradeIdentity.AccountingEvidenceFingerprint(evidence))
            return false;
        var quantity = Math.Abs(effect.LongQuantityChange);
        var gross = StatementTradeRules.BrokerGross(quantity, price);
        return effect.LongQuantityChange > 0m
            ? evidence.Closing is null && effect.LongBasisChange == gross &&
                evidence.Opening == new SecurityTradePosting(SecurityTradePostingKind.OpenLong, quantity, gross)
            : evidence.Opening is null && effect.LongBasisChange < 0m &&
                evidence.Closing == new SecurityTradePosting(SecurityTradePostingKind.CloseLong, quantity, gross, -effect.LongBasisChange);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TradeFillAccountingEvidence))]
internal sealed partial class StatementFillJsonContext : JsonSerializerContext;
