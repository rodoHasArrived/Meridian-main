using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed partial class StatementTradeLedger
{
    private readonly HashSet<(DateOnly Date, decimal Amount)> _charges = [];

    internal const string ChargeConflict =
        "The same charge may already be included in a trade. Reconcile the trade and the separate commission before posting.";

    internal bool IncludesCharge(AcceptedFinancialTransaction source) =>
        source.Record.CashAmount < 0m && _charges.Contains((source.Record.TradeDate, -source.Record.CashAmount));

    private void CheckCommissions(ClassificationPopulation population, LedgerJournalEntryRecord[] scoped)
    {
        var account = population.Subject.FundAccountId.ToString("D");
        var standalone = new HashSet<(DateOnly Date, decimal Amount)>();
        foreach (var record in scoped)
        {
            var entry = record.Entry;
            var date = entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
            if (record.PostingKind != LedgerPostingKindDto.Originating || _corrected.Contains(entry.JournalEntryId))
                continue;
            if (IsOrderFill(record) || record.RuleId == LedgerStatementTradeMetadata.RuleId)
            {
                var fee = Number(record, LedgerStatementTradeMetadata.FeesTag) ??
                    Number(record, "tradeFill.charges") ?? Number(record, "tradeFill.commission");
                if (fee is > 0m)
                {
                    _charges.Add((date, fee.Value));
                    if (DateOnly.TryParseExact(Tag(record, "settlementDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var settled))
                        _charges.Add((settled, fee.Value));
                }
                continue;
            }

            foreach (var line in entry.Lines.Where(line => line.Debit > 0m))
            {
                if (entry.Metadata.ActivityType is "trade-commission" or "execution.trade-commission" or "execution.trade-fee")
                    _charges.Add((date, line.Debit));
                else if (line.Account == LedgerAccounts.CommissionExpenseFor(account) || line.Account == LedgerAccounts.CommissionPayableFor(account))
                    standalone.Add((date, line.Debit));
            }
        }
        foreach (var trade in population.Transactions.Where(IsTrade))
        {
            var row = trade.Record;
            if (row.FeesCommission is not { } fee || fee == 0m)
                continue;
            fee = Math.Abs(fee);
            _charges.Add((row.TradeDate, fee));
            if (row.SettlementDate is { } settlement)
                _charges.Add((settlement, fee));
            if (standalone.Contains((row.TradeDate, fee)) || row.SettlementDate is { } date && standalone.Contains((date, fee)))
                _issues[trade.EconomicId] = ChargeConflict;
        }
    }
}
