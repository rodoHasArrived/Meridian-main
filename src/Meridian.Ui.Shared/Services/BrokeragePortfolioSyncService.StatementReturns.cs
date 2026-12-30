using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;

namespace Meridian.Ui.Shared.Services;

public sealed record ReturnMovement(DateOnly Date, decimal Amount, string Currency, string Category,
    string TransactionId, string? EconomicId, string? Revision, string? Run, string Decision,
    Guid? Journal, string? Evidence, Guid? Counterparty = null, string? OtherEconomicId = null,
    string? OtherRevision = null, Guid? Batch = null)
{
    internal bool Capital => Category is "Deposit" or "Withdrawal" or "Transfer";
}

public sealed partial class BrokeragePortfolioSyncService
{
    internal static AccountReturnHistory ProjectHistory(Guid account, string currency,
        IReadOnlyList<AccountBalanceSnapshotDto> timeline, IReadOnlyList<BrokerageCashFlowEntryDto> synced,
        BrokerageActivityCoverageReportDto coverage, StatementReturnEvidence evidence)
    {
        var balances = timeline.OrderBy(b => b.AsOfDate).ToArray();
        if (balances.Length < 2 || balances.Any(b => b.AccountId != account || b.SecuritiesMarketValue is null)
            || balances.Select(b => b.AsOfDate).Distinct().Count() != balances.Length)
            return new([], [], ["Supply distinct dated closing balances with securities values for this account."], []);
        var from = balances[0].AsOfDate;
        var to = balances[^1].AsOfDate;
        var issues = evidence.Issues.ToList();
        var notes = new List<string>();
        var movements = new List<ReturnMovement>();
        var transactions = new Dictionary<string, ReturnMovement>(StringComparer.Ordinal);
        var copies = new List<(ReturnMovement Copy, decimal OriginalAmount)>();
        var events = new Dictionary<string, ReturnMovement>(StringComparer.Ordinal);
        var statementAmounts = new HashSet<(DateOnly, decimal)>();
        var windows = evidence.Windows.Where(w => CashCurrency(w.Currency) == currency).ToArray();
        if (CashCurrency(currency) is null || balances.Any(b => CashCurrency(b.Currency) != currency)
            || windows.Length != evidence.Windows.Count)
            issues.Add($"Unsupported currency. Supply all balances and activity in {currency}.");

        // An opening close already contains that day's activity. Never round partial UTC days up.
        if (to == DateOnly.MaxValue)
            return new([], [], ["Select a closing date with a representable following day."], []);
        var cursor = from.AddDays(1);
        var brokerDays = new List<(DateOnly Start, DateOnly End)>();
        if (coverage.Status is "Gaps" or "Covered")
        {
            foreach (var interval in coverage.CoveredIntervals)
            {
                var start = interval.FromInclusive.UtcDateTime;
                var end = interval.UntilExclusive.UtcDateTime;
                brokerDays.Add((DateOnly.FromDateTime(start).AddDays(start.TimeOfDay == TimeSpan.Zero ? 0 : 1),
                    DateOnly.FromDateTime(end).AddDays(-1)));
            }
        }
        var ranges = brokerDays.Concat(windows.Select(w => (w.Start, w.End)));
        foreach (var (start, end) in ranges.OrderBy(r => r.Start))
        {
            if (end < cursor || start > to || end < start)
                continue;
            if (start > cursor)
                Missing(cursor, start.AddDays(-1));
            if (end >= to)
            {
                cursor = to.AddDays(1);
                break;
            }
            cursor = end.AddDays(1);
        }
        if (cursor <= to)
            Missing(cursor, to);
        void Missing(DateOnly first, DateOnly last) =>
            issues.Add($"Sync or supply accepted activity from {first:yyyy-MM-dd} through {last:yyyy-MM-dd}.");

        foreach (var decision in evidence.Decisions)
        {
            var source = decision.Source;
            var row = source.Record;
            if (row.TradeDate == default)
            {
                issues.Add($"Supply the missing activity date for {source.EconomicId}.");
                continue;
            }
            if (row.TradeDate <= from || row.TradeDate > to)
                continue;
            var id = string.IsNullOrWhiteSpace(row.ExternalTransactionId) ? source.EconomicId : row.ExternalTransactionId;
            if (string.IsNullOrWhiteSpace(source.EconomicId) || string.IsNullOrWhiteSpace(source.RevisionId) ||
                string.IsNullOrWhiteSpace(source.RunId))
            {
                issues.Add($"Restore the statement identity and revision for {row.TradeDate:yyyy-MM-dd}.");
                continue;
            }
            if (CashCurrency(row.Currency) != currency)
                issues.Add($"{id}: unsupported currency {row.Currency ?? "unknown"}. Supply activity in {currency}.");
            var category = StatementCategory(decision);
            if (category is null)
            {
                issues.Add($"{row.TradeDate:yyyy-MM-dd} {id}: unclassified or unresolved ({decision.Status}). Review statement accounting and post or independently resolve the movement.");
                continue;
            }
            var journal = decision.Recognition;
            var review = decision.Review;
            var movement = new ReturnMovement(row.TradeDate, category is "Duplicate" or "Declaration" ? 0 : row.CashMovement,
                currency, category, id, source.EconomicId, source.RevisionId, source.RunId,
                journal is not null && decision.Status == ClassificationStatus.Posted
                    ? $"Posted {journal.Treatment}" + (journal.RuleId is null ? "" : $" rule {journal.RuleId} v{journal.RuleRevision}")
                    : $"Approved exclusion {review?.CommandId}",
                decision.Status == ClassificationStatus.Posted ? journal?.JournalEntryId : null, review?.EvidenceId ?? journal?.Key, review?.Review?.CounterpartyAccountId,
                review?.Review?.CounterpartyEconomicId, review?.Review?.CounterpartyRevisionId, source.BatchId);
            if (category == "Duplicate")
                copies.Add((movement, row.CashMovement));
            else
            {
                if (events.TryGetValue(source.EconomicId, out var prior) || transactions.TryGetValue(id, out prior))
                {
                    if (prior != movement)
                        issues.Add($"Resolve overlapping statement revisions for {id}.");
                    continue;
                }
                transactions.Add(id, movement);
                events.Add(source.EconomicId, movement);
                statementAmounts.Add((movement.Date, movement.Amount));
            }
            movements.Add(movement);
        }

        // A broker can report the ID of the excluded copy instead of the surviving statement ID.
        foreach (var (copy, amount) in copies)
        {
            if (copy.OtherEconomicId is null || !events.TryGetValue(copy.OtherEconomicId, out var kept) ||
                kept.Revision != copy.OtherRevision || kept.Amount != amount || kept.Date != copy.Date ||
                (transactions.TryGetValue(copy.TransactionId, out var prior) && prior != kept))
                issues.Add($"Verify the retained transaction and revision for duplicate {copy.TransactionId}.");
            else
                transactions[copy.TransactionId] = kept;
        }

        foreach (var entry in synced)
        {
            var date = DateOnly.FromDateTime(entry.PostedAt.UtcDateTime);
            if (date <= from || date > to)
                continue;
            var id = entry.TransactionId;
            if (string.IsNullOrWhiteSpace(id) || CashCurrency(entry.Currency) != currency)
            {
                issues.Add($"{date:yyyy-MM-dd}: verify broker transaction identity and currency ({entry.Currency}).");
                continue;
            }
            if (transactions.TryGetValue(id, out var same))
            {
                if (same.Date != date || same.Amount != entry.Amount ||
                    (same.Category != entry.Category &&
                     !(entry.Category == "Trade" && same.Category is "Purchase" or "Sale")))
                    issues.Add($"Reconcile conflicting broker and statement evidence for {id}.");
                continue;
            }
            // A partial or failed read can corroborate a retained row but cannot add a new
            // movement to a day that only the statement attests to.
            if (!brokerDays.Any(range => range.Start <= date && date <= range.End))
            {
                issues.Add($"Verify broker movement {id} on {date:yyyy-MM-dd} against the statement or resync the full day.");
                continue;
            }
            if (statementAmounts.Contains((date, entry.Amount)))
                issues.Add($"Confirm whether broker row {id} duplicates statement activity on {date:yyyy-MM-dd}.");
            if (entry.Category is PerformanceReturnFigures.UnclassifiedCategory or HoldingTransferCategory)
                issues.Add($"Classify broker movement {id} on {date:yyyy-MM-dd} before measuring returns.");
            var observed = new ReturnMovement(date, entry.Amount, currency, entry.Category, id, null, null, null,
                "Synchronized", null, id);
            movements.Add(observed);
            transactions.Add(id, observed);
        }

        var ordered = movements.OrderBy(m => m.Date).ThenBy(m => m.TransactionId, StringComparer.Ordinal).ToArray();
        var flows = ordered.Where(m => m.Capital).Select(m => new AccountCapitalFlow(account, m.TransactionId,
            m.Date, m.Amount, m.Category == "Transfer")
        {
            TransferJournal = m.Category == "Transfer" ? m.Journal : null,
            Counterparty = m.Counterparty,
            EconomicId = m.EconomicId,
            Revision = m.Revision,
            OtherEconomicId = m.OtherEconomicId,
            OtherRevision = m.OtherRevision
        }).ToArray();
        var values = balances.Select(b => new AccountValuation(b.AsOfDate, Equity(b))).ToArray();
        // Check each interval separately so opposite missing movements cannot hide one another.
        var index = 0;
        for (var i = 1; i < balances.Length; i++)
        {
            var residual = balances[i].CashBalance - balances[i - 1].CashBalance;
            while (index < ordered.Length && ordered[index].Date <= balances[i].AsOfDate)
                residual -= ordered[index++].Amount;
            if (residual != 0)
                issues.Add(FormattableString.Invariant($"Unexplained cash residual {residual} {currency} at {balances[i].AsOfDate:yyyy-MM-dd}. Reconcile missing or duplicated activity and settlement dates."));
        }
        var investment = ordered.Where(m => !m.Capital).Sum(m => m.Amount);
        var revaluation = values[^1].Value - balances[^1].CashBalance - (values[0].Value - balances[0].CashBalance);
        notes.Add(string.Create(CultureInfo.InvariantCulture,
            $"Opening {values[0].Value} + net capital {flows.Sum(f => f.Amount)} + investment cash {investment} + change in securities and accruals {revaluation} = closing {values[^1].Value} {currency}."));
        foreach (var m in ordered.Where(m => m.Run is not null))
            notes.Add(FormattableString.Invariant($"{m.Date:yyyy-MM-dd} {m.Category} {m.Amount} {currency}, transaction {m.TransactionId}, event {m.EconomicId}, statement {m.Run}, revision {m.Revision}, {m.Decision.Trim()}, evidence {m.Journal?.ToString() ?? m.Evidence}."));
        return new(values, flows, issues, notes) { Currency = currency, Movements = ordered };
    }

    private static string? StatementCategory(ClassificationDecision decision)
    {
        if (decision is { Status: ClassificationStatus.Posted, Recognition: { } claim } && claim.JournalEntryId != Guid.Empty
            && TransactionClassifier.SameRevision(claim.Source, decision.Source))
            return claim.Treatment switch
            {
                StatementTreatment.InternalTransfer when decision.Review?.Review is
                { CounterpartyAccountId: not null, CounterpartyEconomicId: not null, CounterpartyRevisionId: not null } => "Transfer",
                StatementTreatment.CashInterest => "Interest",
                StatementTreatment.DividendDeclaration => "Declaration",
                StatementTreatment.DividendReceipt => "Dividend",
                StatementTreatment.Commission => "Fee",
                StatementTreatment.WithholdingTax => WithholdingTaxCategory,
                StatementTreatment.BorrowFee or StatementTreatment.PaymentInLieu => "Financing",
                _ => null
            };

        // An exclusion settles ledger scope, not cash direction. Use only explicit canonical types
        // after independent approval. Never infer a deposit from the sign or the description.
        if (decision is not
            {
                Status: ClassificationStatus.Excluded,
                Review: { Review: { Action: ClassificationReviewAction.ApproveExclusion } review } change
            }
            || string.IsNullOrWhiteSpace(change.EvidenceId) || !TransactionClassifier.SameRevision(review.Source, decision.Source))
            return null;
        if (review.CounterpartyEconomicId is not null)
            return "Duplicate";
        var row = decision.Source.Record;
        // The CSV artifact renders many different activities as "trade". The original
        // provider code and typed broker subtype carry the more specific evidence.
        var provider = ExplicitCategory(row.ProviderActivityCode);
        var subtype = ExplicitCategory(row.ActivitySubtype);
        if (string.Equals(row.ActivitySubtype, "TradeFill", StringComparison.OrdinalIgnoreCase))
        {
            // A retained fill has a signed quantity. Cash alone cannot distinguish a sale from a deposit.
            if (row.Quantity == 0 || row.Price <= 0 || string.IsNullOrWhiteSpace(row.Symbol))
                return null;
            subtype = row.Quantity > 0 ? "Purchase" : "Sale";
        }
        if (provider is not null && subtype is not null && provider != subtype)
            return null;
        var category = provider ?? subtype;
        var generic = ExplicitCategory(row.ActivityType);
        if (category is null)
        {
            if (!string.IsNullOrWhiteSpace(row.ProviderActivityCode) || !string.IsNullOrWhiteSpace(row.ActivitySubtype))
                return null;
            category = generic;
        }
        else if (generic is not null && generic != category &&
            !(generic == "Fee" && category is WithholdingTaxCategory or "Financing") &&
            !(generic == "Dividend" && category == "Financing" && provider == "Financing"))
            return null;

        return category switch
        {
            "Deposit" or "Sale" or "Dividend" or "Interest" when row.CashMovement > 0 => category,
            "Withdrawal" or "Purchase" or "Fee" or WithholdingTaxCategory or "Financing" when row.CashMovement < 0 => category,
            _ => null
        };
    }

    private static string? ExplicitCategory(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;
        var type = BrokerCashTransferTypes.TryClassify(code, out var normalized) ? normalized! : code;
        return type.Trim().Replace("-", "").Replace("_", "").ToUpperInvariant() switch
        {
            "DEPOSIT" or "CONTRIBUTION" or "CASHDEPOSIT" => "Deposit",
            "WITHDRAWAL" or "CASHWITHDRAWAL" => "Withdrawal",
            "BUY" or "PURCHASE" => "Purchase",
            "SELL" or "SALE" => "Sale",
            "DIVIDEND" or "CASHDIVIDEND" or "DIVIDENDRECEIPT" or "DIV" => "Dividend",
            "INTEREST" or "CREDITINTEREST" or "INT" => "Interest",
            "FEE" or "COMMISSION" => "Fee",
            "TAX" or "WITHHOLDING" or "WITHHOLDINGTAX" or "DIVIDENDWITHHOLDING" or "TAXWITHHOLDING" => WithholdingTaxCategory,
            "MARGININTEREST" or "BORROWFEE" or "PAYMENTINLIEU" or "FINANCING" => "Financing",
            "TRANSFER" or "CASHTRANSFER" or "ACATSCASH" or "CASHJOURNAL" => "Transfer",
            _ => null
        };
    }
}
