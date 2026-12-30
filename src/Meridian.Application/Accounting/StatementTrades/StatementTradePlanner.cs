using System.Globalization;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.FSharp.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.StatementTrades;

/// <summary>A lot that a sale takes, exactly as it was reviewed.</summary>
internal sealed record StatementTradeRelief(LedgerTaxLotRecord Lot, decimal Quantity, decimal Cost);

/// <summary>One trade that can post, with everything its journal needs.</summary>
/// <param name="Purchase">The lots a purchase adds; empty for a sale.</param>
/// <param name="Sale">The lots a sale takes; empty for a purchase.</param>
internal sealed record StatementTradePosting(
    StatementTradeScope Scope, AcceptedFinancialTransaction Source, SecurityDetailDto Security, string Symbol, StatementTradeCash Cash,
    IReadOnlyList<AccountOpeningLotPart> Purchase, IReadOnlyList<StatementTradeRelief> Sale, LedgerAccountTaxLotPolicyRecord? Policy)
{
    public bool IsBuy => Sale.Count == 0;
    public decimal Quantity => Math.Abs(Source.Record.Quantity);
    public decimal SaleCost => Sale.Sum(static relief => relief.Cost);
    public LedgerAccount CarryingAccount => StatementTradePlanner.CarryingAccount(Security.SecurityId, Symbol, Scope.Account);
}

/// <summary>What the books and the Security Master hold for the traded securities, read once for a review.</summary>
/// <param name="Scope">Supplies the journal scope of a trade, including the document that shows it.</param>
/// <param name="Security">The security a trade names, or null when it is not known for certain.</param>
/// <param name="Method">How a sale chooses its lots when no policy covers the security yet.</param>
internal sealed record StatementTradeFacts(
    string Currency, DateOnly OpeningStatementDate, string Account,
    Func<AcceptedFinancialTransaction, StatementTradeScope> Scope,
    Func<AcceptedFinancialTransaction, SecurityDetailDto?> Security,
    IReadOnlyList<LedgerJournalEntryRecord> Journals,
    IReadOnlyDictionary<Guid, IReadOnlyList<LedgerTaxLotRecord>> Lots,
    IReadOnlyDictionary<Guid, IReadOnlyList<CorporateActionDto>> CorporateActions,
    IReadOnlyList<LedgerAccountTaxLotPolicyRecord> Policies,
    LedgerTaxLotReliefMethod Method);

internal sealed record StatementTradePlan(IReadOnlyList<LedgerStatementTradeDto> Trades, IReadOnlyList<StatementTradePosting> Postings, int DividedPurchases);

/// <summary>
/// Turns the open trades of a period into lots bought and lots sold, in trade order. It never fills a
/// gap: a trade it cannot state exactly is named with the reason, and so is every later trade of the
/// same security, because their cost would depend on it.
/// </summary>
internal static class StatementTradePlanner
{
    private static readonly string[] LotJournalTags =
        [OpenLotSuccessors.JournalFingerprintTag, OpenLotCapitalReturn.JournalFingerprintTag, OpenLotFactorPaydown.JournalFingerprintTag];

    public static LedgerAccount CarryingAccount(Guid securityId, string symbol, string account)
        => LedgerAccounts.Securities(LedgerSecurityKey.Resolved(securityId, symbol), account);

    public static StatementTradePlan Read(IReadOnlyList<StatementTrade> trades, StatementTradeFacts facts)
    {
        var lots = facts.Lots.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToList());
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var views = new List<LedgerStatementTradeDto>();
        var postings = new List<StatementTradePosting>();
        // A statement gives no time of day. Buying before selling on one day never invents a short sale.
        foreach (var trade in trades.OrderBy(static trade => trade.Source.Record.TradeDate).ThenBy(static trade => trade.IsBuy ? 0 : 1)
            .ThenBy(static trade => trade.Source.EconomicId, StringComparer.Ordinal))
        {
            var security = facts.Security(trade.Source);
            var symbol = security is null ? trade.Source.Record.Symbol.Trim() : AccountOpeningReview.Symbol(security, trade.Source.Record.Symbol);
            var key = security?.SecurityId.ToString("N") ?? symbol;
            var view = View(trade, symbol);
            if (trade.State is StatementTradeState.Posted or StatementTradeState.MatchedToOrder or StatementTradeState.Excluded)
            {
                views.Add(Booked(view, trade));
                continue;
            }

            var reason = trade.State == StatementTradeState.Held ? trade.Reason
                : blocked.Contains(key) ? $"An earlier trade of {symbol} must be resolved first."
                : Refusal(trade, security, symbol, facts, lots);
            StatementTradePosting? posting = null;
            if (reason is null)
                (posting, reason) = trade.IsBuy ? Buy(trade, security!, symbol, facts) : Sell(trade, security!, symbol, trades, facts, lots);
            if (posting is null)
            {
                blocked.Add(key);
                views.Add(view with { Status = LedgerStatementTradeStatus.Blocked, Reason = reason });
                continue;
            }

            Apply(posting, lots);
            postings.Add(posting);
            views.Add(Proposed(view, posting));
        }

        return new(views, postings, postings.Count(static posting => posting.Purchase.Count > 1));
    }

    /// <summary>Chooses the lots a sale takes. Null when the open lots do not cover it.</summary>
    public static IReadOnlyList<StatementTradeRelief>? Relieve(IReadOnlyList<LedgerTaxLotRecord> lots, DateOnly saleDate, decimal quantity, LedgerTaxLotReliefMethod method)
    {
        var open = lots.Where(lot => lot.OpenQuantity > 0m && lot.AcquiredDate <= saleDate).ToArray();
        if (open.Sum(static lot => lot.OpenQuantity) < quantity)
            return null;
        return [.. new OpenLotReliefService().Select([.. open.Select(static lot => lot.ToOpenLot())], quantity, method.ToReliefMethod()).Selections
            .Select(selected => new StatementTradeRelief(open.Single(lot => lot.TaxLotRecordId == selected.TaxLotRecordId), selected.Quantity, selected.FunctionalCostBasis))];
    }

    public static LedgerAccountTaxLotPolicyRecord? EffectivePolicy(IEnumerable<LedgerAccountTaxLotPolicyRecord> policies, LedgerAccount account, DateOnly date)
        => policies.Where(policy => policy.Account == account && policy.EffectiveDate <= date).OrderByDescending(static policy => policy.EffectiveDate).FirstOrDefault();

    private static string? Refusal(StatementTrade trade, SecurityDetailDto? security, string symbol,
        StatementTradeFacts facts, Dictionary<Guid, List<LedgerTaxLotRecord>> lots)
    {
        var row = trade.Source.Record;
        if (row.TradeDate <= facts.OpeningStatementDate)
            return $"The account's opening already includes activity up to {Date(facts.OpeningStatementDate)}. Exclude this trade in Statement accounting.";
        if (StatementTradeLedger.IsReversal(trade.Source))
            return "This row reverses or corrects another trade. Correct that trade instead.";
        if (!StatementTradeLedger.Supported(row))
            return "Check the transaction type, signed quantity, trade and settlement dates. Only long purchases and sales are supported. Only a sale can report a gain.";
        if (!Same(row.Currency, facts.Currency))
            return $"The trade is in {row.Currency}, and the book is kept in {facts.Currency}.";
        if (row.Price <= 0m || row.CashAmount == 0m)
            return "The row has no price or no cash. It may be a transfer, a dividend or a corporate action, which cannot be posted here yet.";
        if (AccountOpeningReview.Unsupported(security, facts.Currency, AccountOpeningReview.OpeningInstant(row.TradeDate.AddDays(-1))) is { } unsupported)
            return $"{symbol} {unsupported}.";

        var id = security!.SecurityId;
        if (facts.Journals.Any(journal => StatementTradeLedger.IsOrderFill(journal) && (journal.Entry.Metadata.SecurityId is { } held ? held == id
                : Same(journal.Entry.Metadata.Symbol, symbol))))
            return $"Trades of {symbol} in this account post from broker orders, which keep their own lots. This one matches none of them, so check it against the orders.";
        var open = lots.GetValueOrDefault(id) ?? [];
        if (open.Select(static lot => lot.BookPositionId).Distinct().Count() > 1)
            return $"The book keeps {symbol} of this account in more than one position. Correct that first.";
        var carrying = CarryingAccount(id, symbol, facts.Account);
        var orderMatters = Method(facts, carrying, row.TradeDate) != LedgerTaxLotReliefMethod.Fifo;
        var laterSale = facts.Journals.Where(journal => journal.Entry.Lines.Any(line => line.Account == carrying && line.Credit > 0m))
            .Select(static journal => journal.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(journal.Entry.Timestamp.UtcDateTime))
            .Where(date => date > row.TradeDate || orderMatters && trade.IsBuy && date == row.TradeDate).Order().Cast<DateOnly?>().FirstOrDefault();
        if (laterSale is { } sold)
            return $"A sale of {symbol} on {Date(sold)} is already posted. Posting this trade now could change which lots it sold.";
        return UnappliedAction(id, symbol, row.TradeDate, facts, open);
    }

    /// <summary>A split or merger changes the lots held. Until it is in the books, their quantity and cost are not known.</summary>
    private static string? UnappliedAction(Guid securityId, string symbol, DateOnly tradeDate, StatementTradeFacts facts, List<LedgerTaxLotRecord> lots)
    {
        var actions = facts.CorporateActions.GetValueOrDefault(securityId, [])
            .Where(action => action.ExDate > facts.OpeningStatementDate && action.ExDate <= tradeDate && !CorporateActionTerms.LeavesLotsUnchanged(action)
                && lots.Any(lot => lot.OpenQuantity > 0m && lot.AcquiredDate < action.ExDate))
            .OrderBy(static action => action.ExDate).ToArray();
        if (actions.Length == 0)
            return null;
        var applied = facts.Journals.Where(journal => journal.Entry.Metadata.SecurityId == securityId
                && journal.Entry.Metadata.Tags is { } tags && LotJournalTags.Any(tags.ContainsKey))
            .Select(static journal => journal.Entry.Metadata.EffectiveDate).Where(date => date >= actions[0].ExDate).Distinct().Count();
        return applied >= actions.Length ? null
            : $"{actions[applied].EventType} of {symbol} on {Date(actions[applied].ExDate)} is not in the books yet. Post it first, because it changes the lots.";
    }

    private static (StatementTradePosting?, string?) Buy(StatementTrade trade, SecurityDetailDto security, string symbol, StatementTradeFacts facts)
    {
        if (StatementTradeCash.Read(trade.Source.Record) is not { } cash)
            return (null, CashMismatch);
        return AccountOpeningLotCost.Split(trade.Quantity, cash.Net) is { } parts
            ? (new(facts.Scope(trade.Source), trade.Source, security, symbol, cash, parts, [], null), null)
            : (null, "The quantity or the cost has more decimals than the ledger can hold exactly.");
    }

    private static (StatementTradePosting?, string?) Sell(StatementTrade trade, SecurityDetailDto security, string symbol,
        IReadOnlyList<StatementTrade> trades, StatementTradeFacts facts, Dictionary<Guid, List<LedgerTaxLotRecord>> lots)
    {
        if (StatementTradeCash.Read(trade.Source.Record) is not { } cash)
            return (null, CashMismatch);
        var date = trade.Source.Record.TradeDate;
        var carrying = CarryingAccount(security.SecurityId, symbol, facts.Account);
        var method = Method(facts, carrying, date);
        if (method is not (LedgerTaxLotReliefMethod.Fifo or LedgerTaxLotReliefMethod.Lifo or LedgerTaxLotReliefMethod.Hifo))
            return (null, $"The account sells {symbol} by {method}, which statement trades do not support yet.");
        var held = lots.GetValueOrDefault(security.SecurityId) ?? [];
        // Other methods could pick a lot bought later that day or afterwards, which the seller did not have yet.
        if (method != LedgerTaxLotReliefMethod.Fifo && (held.Any(lot => lot.OpenQuantity > 0m && lot.AcquiredDate > date)
            || trades.Any(other => other.IsBuy && other.State != StatementTradeState.Excluded && other.Source.Record.TradeDate == date
                && facts.Security(other.Source)?.SecurityId == security.SecurityId)))
            return (null, $"{symbol} was also bought on or after this day, and the statement gives no time. Only first in, first out can decide which lots were sold.");
        if (Relieve(held, date, trade.Quantity, method) is not { } relief)
        {
            var open = held.Where(lot => lot.AcquiredDate <= date).Sum(static lot => lot.OpenQuantity);
            return (null, $"The sale is for {Text(trade.Quantity)}, and the books hold {Text(open)}. An earlier purchase may be missing. Short sales are not supported yet.");
        }

        var cost = relief.Sum(static part => part.Cost);
        if (cost <= 0m || AccountOpeningLotCost.Scale(cost) > 10 || relief.Any(static part => part.Cost <= 0m || AccountOpeningLotCost.Scale(part.Cost) > 10))
            return (null, "The cost of the shares sold needs more decimals than the ledger can hold exactly.");
        if (StatementTradeRules.Gain(cash.Net, cost, trade.Source.Record.ReportedRealizedGain) is null)
            return (null, $"The statement reports a net gain or loss of {Text(trade.Source.Record.ReportedRealizedGain!.Value)}. The selected lots give {Text(cash.Net - cost)} after fees. Check the lot method and basis.");
        return (new(facts.Scope(trade.Source), trade.Source, security, symbol, cash, [], relief, EffectivePolicy(facts.Policies, carrying, date)
            ?? StatementTradeCommandBuilder.NewPolicy(facts.Scope(trade.Source), carrying, method)), null);
    }

    private const string CashMismatch =
        "The cash does not agree with the quantity, price and fees, so the cost or proceeds are not certain. Correct the statement.";

    private static LedgerTaxLotReliefMethod Method(StatementTradeFacts facts, LedgerAccount carrying, DateOnly date)
        => EffectivePolicy(facts.Policies, carrying, date)?.ReliefMethod ?? facts.Method;

    /// <summary>Moves the reviewed lots the way the ledger will, so the next trade sees them.</summary>
    private static void Apply(StatementTradePosting posting, Dictionary<Guid, List<LedgerTaxLotRecord>> lots)
    {
        if (!lots.TryGetValue(posting.Security.SecurityId, out var held))
            lots[posting.Security.SecurityId] = held = [];
        var position = held.Count > 0 ? held[0].BookPositionId : posting.Scope.NewPositionId(posting.Security.SecurityId);
        for (var index = 0; index < posting.Purchase.Count; index++)
            held.Add(StatementTradeCommandBuilder.Lot(posting, index, position));
        foreach (var relief in posting.Sale)
        {
            var before = relief.Lot;
            var left = before.OpenQuantity - relief.Quantity;
            var basis = before.ToOpenLot().OpenFunctionalCostBasis - relief.Cost;
            held[held.FindIndex(lot => lot.TaxLotRecordId == before.TaxLotRecordId)] = before with
            {
                OpenQuantity = left,
                Version = before.Version + 1,
                BasisAdjustment = left == 0m || before.BasisAdjustment is null ? before.BasisAdjustment
                    : new OpenLotBasisAdjustmentDto(posting.Scope.Identity(posting.Source, "batch"), OpenLotBasisAdjustmentReasons.DisposalRelief, left, basis, basis)
            };
        }
    }

    private static LedgerStatementTradeDto View(StatementTrade trade, string symbol)
    {
        var row = trade.Source.Record;
        return new(trade.Source.EconomicId, row.TradeDate, row.SettlementDate, LedgerStatementTradeStatus.Blocked,
            trade.IsBuy ? LedgerStatementTradeSide.Buy : LedgerStatementTradeSide.Sell, symbol, Text(trade.Quantity),
            row.Price > 0m ? Text(row.Price) : null, row.FeesCommission is { } fees ? Text(Math.Abs(fees)) : null,
            StatementTradeCash.Read(row) is { } cash ? Text(cash.Net) : null, null, null, [], trade.Reason);
    }

    private static LedgerStatementTradeDto Proposed(LedgerStatementTradeDto view, StatementTradePosting posting)
        => view with
        {
            Status = LedgerStatementTradeStatus.Ready,
            Cost = Text(posting.IsBuy ? posting.Cash.Net : posting.SaleCost),
            Gain = posting.IsBuy ? null : Text(posting.Cash.Net - posting.SaleCost),
            Lots = [.. posting.Sale.Select(static relief => new LedgerStatementTradeLotDto(relief.Lot.LotId, relief.Lot.AcquiredDate, Text(relief.Quantity), Text(relief.Cost)))],
            Reason = null
        };

    /// <summary>Reads a booked trade back from its own journals, so the page shows what the books hold.</summary>
    private static LedgerStatementTradeDto Booked(LedgerStatementTradeDto view, StatementTrade trade)
    {
        var status = trade.State switch
        {
            StatementTradeState.Posted => LedgerStatementTradeStatus.Posted,
            StatementTradeState.MatchedToOrder => LedgerStatementTradeStatus.MatchedToOrder,
            _ => LedgerStatementTradeStatus.Excluded
        };
        if (status != LedgerStatementTradeStatus.Posted)
            return view with { Status = status };
        var lines = trade.Journals.SelectMany(static journal => journal.Entry.Lines).ToArray();
        var carrying = lines.Where(static line => line.Account.AccountType == LedgerAccountType.Asset && !LedgerCashAccounts.IsCash(line.Account)).ToArray();
        var gain = lines.Where(static line => line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense).Sum(static line => line.Credit - line.Debit);
        return view with
        {
            Status = status,
            Cost = Text(carrying.Sum(static line => Math.Abs(line.Debit - line.Credit))),
            Gain = trade.IsBuy ? null : Text(gain),
            Reason = null
        };
    }

    private static string Text(decimal value) => AccountOpeningReview.Text(value);
    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool Same(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
