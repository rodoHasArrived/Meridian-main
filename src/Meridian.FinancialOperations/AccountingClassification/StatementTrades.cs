using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>Where one accepted purchase or sale stands in the books.</summary>
public enum StatementTradeState
{
    /// <summary>Not in the books and not excluded.</summary>
    Open,
    Posted,

    /// <summary>The same trade is already posted from a broker order.</summary>
    MatchedToOrder,
    Excluded,

    /// <summary>Needs a decision first; the reason says which.</summary>
    Held
}

/// <summary>One accepted activity that changes a quantity held, and what the ledger already has for it.</summary>
/// <param name="Journals">Journals that post it: its own, or those of the matching broker order.</param>
public sealed record StatementTrade(
    AcceptedFinancialTransaction Source, StatementTradeState State, string? Reason, IReadOnlyList<LedgerJournalEntryRecord> Journals)
{
    public bool IsBuy => Source.Record.Quantity > 0m;
    public decimal Quantity => Math.Abs(Source.Record.Quantity);
}

/// <summary>What a trade moved: cash in or out including fees, and the fees within it.</summary>
public sealed record StatementTradeCash(decimal Net, decimal Fees)
{
    private const decimal Cent = 0.01m;

    /// <summary>
    /// Statements differ in whether the stated cash already includes the fees. The stated quantity, price
    /// and fees decide it. Returns null when neither reading agrees with the cash, which is never guessed.
    /// </summary>
    public static StatementTradeCash? Read(StatementCanonicalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var buy = record.Quantity > 0m;
        if (record.Quantity == 0m || record.Price <= 0m || record.CashAmount == 0m || buy == record.CashAmount > 0m)
            return null;
        var stated = Math.Abs(record.CashAmount);
        var fees = Math.Abs(record.FeesCommission ?? 0m);
        var gross = Math.Abs(record.Quantity) * record.Price;
        var charged = buy ? fees : -fees;
        var includes = Math.Abs(stated - (gross + charged));
        var excludes = Math.Abs(stated - gross);
        // Cash is stated in cents, and an average price is often shown to four decimals.
        if (Math.Min(includes, excludes) > Math.Max(Cent, Math.Abs(record.Quantity) * 0.00005m))
            return null;
        var net = includes <= excludes ? stated : stated + charged;
        return net > 0m ? new(net, fees) : null;
    }
}

/// <summary>
/// Compares accepted purchases and sales with the ledger. Statement accounting, the close check and the
/// posting of statement trades all read it, so they can never disagree about what is already booked.
/// </summary>
public sealed class StatementTradeLedger
{
    /// <summary>Activity types of journals that post an order fill.</summary>
    private static readonly HashSet<string> FillActivityTypes = new(StringComparer.OrdinalIgnoreCase) { "trade-fill", "execution.trade-fill" };

    private readonly ILookup<string, LedgerJournalEntryRecord> _posted;
    private readonly HashSet<Guid> _corrected;
    private readonly Dictionary<string, Fill[]> _orders;

    public StatementTradeLedger(ClassificationPopulation population, IReadOnlyList<LedgerJournalEntryRecord> posted)
    {
        ArgumentNullException.ThrowIfNull(population);
        ArgumentNullException.ThrowIfNull(posted);
        _posted = posted.Where(static record => record.RuleId == LedgerStatementTradeMetadata.RuleId
                && record.PostingKind == LedgerPostingKindDto.Originating)
            .ToLookup(static record => Tag(record, LedgerStatementTradeMetadata.EventTag) ?? string.Empty, StringComparer.Ordinal);
        _corrected = posted.Where(static record => record.PostingKind != LedgerPostingKindDto.Originating)
            .Select(static record => record.SourceJournalEntryId).OfType<Guid>().ToHashSet();
        _orders = MatchOrders(population.Transactions.Where(source => IsTrade(source) && !_posted.Contains(source.EconomicId)).ToArray(),
            posted.Where(record => IsOrderFill(record) && !_corrected.Contains(record.Entry.JournalEntryId))
                .Select(Fill.Read).OfType<Fill>().ToArray());
    }

    /// <summary>True for accepted activity that moves a quantity: a purchase, a sale, a transfer or a corporate action.</summary>
    public static bool IsTrade(AcceptedFinancialTransaction source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // A quantity is enough. A row that turns out to be neither a purchase nor a sale is named when it is planned.
        return source.Record.Kind == StatementRecordKind.Transaction && source.Record.Quantity != 0m;
    }

    /// <summary>True when the activity undoes or corrects another one, so it must not post as a new trade.</summary>
    public static bool IsReversal(AcceptedFinancialTransaction source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var row = source.Record;
        return new[] { row.ActivityType, row.ActivitySubtype, row.ProviderActivityCode, row.Description }
            .Any(static text => text is not null && TransactionClassifier.Reversal(text));
    }

    /// <summary>True for a journal that posts an order fill, whose lots a statement trade must not repeat.</summary>
    public static bool IsOrderFill(LedgerJournalEntryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.PostingKind == LedgerPostingKindDto.Originating && record.Entry.Metadata.ActivityType is { } activity
            && FillActivityTypes.Contains(activity);
    }

    /// <summary>Every trade in the population with its state, in trade-date order.</summary>
    public static IReadOnlyList<StatementTrade> Read(ClassificationPopulation population, IReadOnlyList<LedgerJournalEntryRecord> posted)
    {
        // Trades never have a workbench draft, so none are needed to decide them.
        var disposition = new ClassificationDisposition(population, [], posted);
        return [.. population.Transactions.Where(IsTrade).Select(source =>
        {
            var decision = disposition.Evaluate(source);
            var journals = disposition.Trades.JournalsFor(source);
            return decision.Status switch
            {
                ClassificationStatus.Posted => new StatementTrade(source, disposition.Trades.IsMatched(source)
                    ? StatementTradeState.MatchedToOrder : StatementTradeState.Posted, decision.Explanation, journals),
                ClassificationStatus.Excluded => new(source, StatementTradeState.Excluded, decision.Explanation, journals),
                ClassificationStatus.Unsupported when disposition.Duplicates(source) is { Count: > 0 } copies
                    => new(source, StatementTradeState.Held, ClassificationDisposition.Describe(copies), journals),
                ClassificationStatus.Unsupported => new(source, StatementTradeState.Open, null, journals),
                ClassificationStatus.MissingEvidence => new(source, StatementTradeState.Held,
                    "The statement gives this activity no transaction ID, or no account, date or currency. Import a statement that has them.", journals),
                _ => new(source, StatementTradeState.Held, decision.Explanation, journals)
            };
        })];
    }

    internal bool IsMatched(AcceptedFinancialTransaction source) => _orders.ContainsKey(source.EconomicId);

    internal IReadOnlyList<LedgerJournalEntryRecord> JournalsFor(AcceptedFinancialTransaction source)
        => _posted[source.EconomicId].ToArray() is { Length: > 0 } own ? own
            : _orders.TryGetValue(source.EconomicId, out var fills) ? [.. fills.Select(static fill => fill.Record)] : [];

    /// <summary>The decision for a trade this feature posted, or null when it has not posted it.</summary>
    internal ClassificationDecision? Posted(AcceptedFinancialTransaction source)
    {
        if (!_posted.Contains(source.EconomicId))
            return null;
        var journals = _posted[source.EconomicId].ToArray();
        if (journals.Any(journal => _corrected.Contains(journal.Entry.JournalEntryId)))
            return new(source, ClassificationStatus.CorrectionRequired,
                "The journal of this trade was later corrected or reversed. Check that the correction books the trade as it should be, then exclude this row in Statement accounting.");
        return journals.All(journal => Tag(journal, LedgerStatementTradeMetadata.RevisionTag) == source.RevisionId)
            ? new(source, ClassificationStatus.Posted, "Posted from the statement with its tax lots.")
            : new(source, ClassificationStatus.CorrectionRequired,
                "The statement now shows different details from the trade that was posted. Correct the statement, or correct the journal and then exclude this row in Statement accounting.");
    }

    /// <summary>A trade leaves the population only when none of its own journals still stands uncorrected.</summary>
    internal bool CanExclude(AcceptedFinancialTransaction source)
        => _posted[source.EconomicId].All(journal => _corrected.Contains(journal.Entry.JournalEntryId));

    /// <summary>The decision for a trade that is already booked from a broker order, or null.</summary>
    internal ClassificationDecision? Matched(AcceptedFinancialTransaction source)
    {
        if (!_orders.TryGetValue(source.EconomicId, out var fills))
            return null;
        var text = "Already posted from a broker order, so it is not posted again.";
        var fees = Math.Abs(source.Record.FeesCommission ?? 0m);
        if (fills.All(static fill => fill.Commission is not null) && fills.Sum(static fill => fill.Commission!.Value) is var commission && fees != commission)
            text += string.Create(CultureInfo.InvariantCulture, $" The statement shows fees of {fees:0.##########} and the order {commission:0.##########}. Review the difference.");
        return new(source, ClassificationStatus.Posted, text);
    }

    /// <summary>
    /// Pairs each trade with the fills that already post it. The broker's own activity id decides first,
    /// then the same security, side, quantity, price and date, then partial fills that add up exactly.
    /// </summary>
    private static Dictionary<string, Fill[]> MatchOrders(AcceptedFinancialTransaction[] trades, Fill[] fills)
    {
        var matched = new Dictionary<string, Fill[]>(StringComparer.Ordinal);
        if (fills.Length == 0)
            return matched;
        var free = fills.ToList();
        void Pair(Func<AcceptedFinancialTransaction, Fill, bool> same)
        {
            foreach (var trade in trades.Where(trade => !matched.ContainsKey(trade.EconomicId)))
            {
                if (free.FirstOrDefault(fill => same(trade, fill)) is not { } found)
                    continue;
                matched.Add(trade.EconomicId, [found]);
                free.Remove(found);
            }
        }

        Pair(static (trade, fill) => fill.BrokerActivityId is { } id && id == trade.Record.ExternalTransactionId?.Trim()
            && fill.SignedQuantity == trade.Record.Quantity);
        Pair(static (trade, fill) => fill.Is(trade.Record) && fill.SignedQuantity == trade.Record.Quantity && fill.Price == trade.Record.Price);

        foreach (var group in trades.Where(trade => !matched.ContainsKey(trade.EconomicId))
            .GroupBy(static trade => (Key(trade.Record), Math.Sign(trade.Record.Quantity), trade.Record.TradeDate)).Select(static group => group.ToArray()))
        {
            var parts = free.Where(fill => fill.Is(group[0].Record) && Math.Sign(fill.SignedQuantity) == Math.Sign(group[0].Record.Quantity)).ToArray();
            if (parts.Length == 0 || parts.Sum(static fill => fill.SignedQuantity) != group.Sum(static trade => trade.Record.Quantity)
                || parts.Sum(static fill => fill.SignedQuantity * fill.Price) != group.Sum(static trade => trade.Record.Quantity * trade.Record.Price))
                continue;
            foreach (var trade in group)
                matched.Add(trade.EconomicId, parts);
            free.RemoveAll(parts.Contains);
        }

        return matched;
    }

    private static string Key(StatementCanonicalRecord record)
        => record.SecurityId?.ToString("N") ?? record.Symbol.Trim().ToUpperInvariant();

    private static string? Tag(LedgerJournalEntryRecord record, string key) => record.Entry.Metadata.Tags?.GetValueOrDefault(key);

    private sealed record Fill(LedgerJournalEntryRecord Record, string? BrokerActivityId, decimal SignedQuantity, decimal Price, decimal? Commission, DateOnly Date)
    {
        private static readonly TimeZoneInfo ExchangeZone = TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone)
            ? zone : TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        public static Fill? Read(LedgerJournalEntryRecord record)
        {
            var quantity = Number(Tag(record, LedgerStatementTradeMetadata.QuantityTag));
            var price = Number(Tag(record, LedgerStatementTradeMetadata.PriceTag));
            var side = Tag(record, LedgerStatementTradeMetadata.SideTag);
            if (quantity is not > 0m || price is not > 0m || side is not (LedgerStatementTradeMetadata.Buy or LedgerStatementTradeMetadata.Sell))
                return null;
            var id = Tag(record, "brokerActivityId")?.Trim();
            return new(record, string.IsNullOrEmpty(id) ? null : id, side == LedgerStatementTradeMetadata.Buy ? quantity.Value : -quantity.Value, price.Value,
                Number(Tag(record, "tradeFill.commission")),
                // The journal date is a UTC date, which is already tomorrow for a late fill in New York.
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(record.Entry.Timestamp, ExchangeZone).DateTime));
        }

        public bool Is(StatementCanonicalRecord trade)
            => Date == trade.TradeDate && (trade.SecurityId is { } security && Record.Entry.Metadata.SecurityId is { } held ? security == held
                : string.Equals(trade.Symbol.Trim(), Record.Entry.Metadata.Symbol?.Trim(), StringComparison.OrdinalIgnoreCase));

        private static decimal? Number(string? text)
            => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
