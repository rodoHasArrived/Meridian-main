using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.FSharp.Ledger;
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
    public bool NeedsReview { get; init; }
    public bool IsBuy => Source.Record.Quantity > 0m;
    public decimal Quantity => Math.Abs(Source.Record.Quantity);
}

/// <summary>What a trade moved: cash in or out including fees, and the fees within it.</summary>
public sealed record StatementTradeCash(decimal Net, decimal Fees)
{
    /// <summary>
    /// Statements differ in whether the stated cash already includes the fees. The stated quantity, price
    /// and fees decide it. Returns null when neither reading agrees with the cash, which is never guessed.
    /// </summary>
    public static StatementTradeCash? Read(StatementCanonicalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return StatementTradeRules.Consideration(record.Quantity, record.Price, record.CashAmount, record.FeesCommission ?? 0m) is { } cash
            ? new(cash.Net, cash.Fees) : null;
    }
}

/// <summary>
/// Compares accepted purchases and sales with the ledger. Statement accounting, the close check and the
/// posting of statement trades all read it, so they can never disagree about what is already booked.
/// </summary>
public sealed partial class StatementTradeLedger
{
    /// <summary>Activity types of journals that post an order fill.</summary>
    private static readonly HashSet<string> FillActivityTypes = new(StringComparer.OrdinalIgnoreCase) { "trade-fill", "execution.trade-fill" };

    private readonly ILookup<string, LedgerJournalEntryRecord> _posted;
    private readonly HashSet<Guid> _corrected;
    private readonly Dictionary<string, Fill[]> _orders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _issues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StatementTradeReceipt> _receipts = new(StringComparer.Ordinal);

    public StatementTradeLedger(ClassificationPopulation population, IReadOnlyList<LedgerJournalEntryRecord> posted)
    {
        ArgumentNullException.ThrowIfNull(population);
        ArgumentNullException.ThrowIfNull(posted);
        var scoped = posted.Where(record => (record.Entry.Metadata.LedgerBook is null ||
                Guid.TryParse(record.Entry.Metadata.LedgerBook, out var book) && book == population.Subject.LedgerBookId) &&
            record.AccountingBasis == population.Book.AccountingBasis &&
            (record.Entry.Metadata.FinancialAccountId is null ||
                Guid.TryParse(record.Entry.Metadata.FinancialAccountId, out var account) && account == population.Subject.FundAccountId)).ToArray();
        _posted = scoped.Where(static record => record.RuleId == LedgerStatementTradeMetadata.RuleId
                && record.PostingKind == LedgerPostingKindDto.Originating)
            .ToLookup(static record => Tag(record, LedgerStatementTradeMetadata.EventTag) ?? string.Empty, StringComparer.Ordinal);
        _corrected = scoped.Where(static record => record.PostingKind != LedgerPostingKindDto.Originating)
            .Select(static record => record.SourceJournalEntryId).OfType<Guid>().ToHashSet();
        var trades = population.Transactions.Where(source => IsTrade(source) && !_posted.Contains(source.EconomicId)).ToArray();
        if (trades.Length > 0 || _posted.Count > 0)
        {
            var orders = scoped.Where(record => IsOrderFill(record) && !_corrected.Contains(record.Entry.JournalEntryId)).ToArray();
            CheckPostedTrades(orders);
            if (trades.Length > 0)
                MatchOrders(WithoutApprovedCopies(population, trades), orders.Select(Fill.Read).OfType<Fill>().ToArray(),
                    population.Book.BaseCurrency);
        }
        CheckCommissions(population, scoped);
    }

    /// <summary>True for accepted activity that moves a quantity: a purchase, a sale, a transfer or a corporate action.</summary>
    public static bool IsTrade(AcceptedFinancialTransaction source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // A quantity is enough. A row that turns out to be neither a purchase nor a sale is named when it is planned.
        return source.Record.Kind == StatementRecordKind.Transaction && source.Record.Quantity != 0m;
    }

    public static bool Supported(StatementCanonicalRecord row) =>
        StatementTradeRules.Supported(row.Quantity, row.TradeDate, row.SettlementDate, row.ReportedRealizedGain,
            [row.ActivityType, row.ActivitySubtype!, row.ProviderActivityCode!, row.ActivityCategory!]);

    internal static bool CanRepeat(AcceptedFinancialTransaction left, AcceptedFinancialTransaction right)
        => !IsTrade(left) && !IsTrade(right) || IsTrade(left) && IsTrade(right)
            && left.EconomicId != right.EconomicId && left.RunId != right.RunId && !IsReversal(left) && !IsReversal(right)
            && Supported(left.Record) && Supported(right.Record) && left.Record.ReportedRealizedGain == right.Record.ReportedRealizedGain
            && StatementTradeCash.Read(left.Record) is { } cash && StatementTradeCash.Read(right.Record) == cash
            && NetKey(left.Record, cash) == NetKey(right.Record, cash);

    private static string NetKey(StatementCanonicalRecord row, StatementTradeCash cash) =>
        FinancialEventIdentity.EconomicKey(row with
        {
            FeesCommission = cash.Fees,
            CashAmount = row.Quantity > 0m ? -cash.Net : cash.Net
        });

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
        return Read(population, disposition);
    }

    public static async Task<IReadOnlyList<StatementTrade>> ReadAsync(ClassificationPopulation population,
        IReadOnlyList<LedgerJournalEntryRecord> posted, ILedgerJournalStore store, CancellationToken ct)
    {
        var disposition = new ClassificationDisposition(population, [], posted);
        await disposition.Trades.VerifyAsync(population, posted, store, ct).ConfigureAwait(false);
        return Read(population, disposition);
    }

    private static IReadOnlyList<StatementTrade> Read(ClassificationPopulation population, ClassificationDisposition disposition) =>
        [.. population.Transactions.Where(IsTrade).Select(source =>
        {
            var decision = disposition.Evaluate(source);
            var journals = disposition.Trades.JournalsFor(source);
            return decision.Status switch
            {
                ClassificationStatus.Posted => new StatementTrade(source, disposition.Trades.IsMatched(source)
                    ? StatementTradeState.MatchedToOrder : StatementTradeState.Posted, decision.Explanation, journals),
                ClassificationStatus.CorrectionRequired when disposition.Trades.IsMatched(source)
                    => new StatementTrade(source, StatementTradeState.MatchedToOrder, decision.Explanation, journals) { NeedsReview = true },
                ClassificationStatus.Excluded => new(source, StatementTradeState.Excluded, decision.Explanation, journals),
                ClassificationStatus.Unsupported when disposition.Duplicates(source) is { Count: > 0 } copies
                    => new(source, StatementTradeState.Held, ClassificationDisposition.Describe(copies), journals),
                ClassificationStatus.Unsupported => new(source, StatementTradeState.Open, null, journals),
                ClassificationStatus.MissingEvidence => new(source, StatementTradeState.Held,
                    "The statement gives this activity no transaction ID, or no account, date or currency. Import a statement that has them.", journals),
                _ => new(source, StatementTradeState.Held, decision.Explanation, journals)
            };
        })];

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
        if (_issues.TryGetValue(source.EconomicId, out var reason))
            return new(source, ClassificationStatus.CorrectionRequired, reason);
        return journals.All(journal => Tag(journal, LedgerStatementTradeMetadata.RevisionTag) == source.RevisionId)
            ? new ClassificationDecision(source, ClassificationStatus.Posted, "Posted from the statement with its tax lots.")
            { Trade = _receipts.GetValueOrDefault(source.EconomicId) }
            : new(source, ClassificationStatus.CorrectionRequired,
                "The statement now shows different details from the trade that was posted. Correct the statement, or correct the journal and then exclude this row in Statement accounting.");
    }

    /// <summary>A trade leaves the population only when none of its own journals still stands uncorrected.</summary>
    internal bool CanExclude(AcceptedFinancialTransaction source)
        => !_orders.ContainsKey(source.EconomicId) && _posted[source.EconomicId].All(journal => _corrected.Contains(journal.Entry.JournalEntryId));

    /// <summary>The decision for a trade that is already booked from a broker order, or null.</summary>
    internal ClassificationDecision? Matched(AcceptedFinancialTransaction source)
    {
        if (_issues.TryGetValue(source.EconomicId, out var reason))
            return new(source, ClassificationStatus.CorrectionRequired, reason);
        return _orders.ContainsKey(source.EconomicId)
            ? new ClassificationDecision(source, ClassificationStatus.Posted, "Already posted from a broker order, so it is not posted again.")
            { Trade = _receipts.GetValueOrDefault(source.EconomicId) } : null;
    }

    private static string? Tag(LedgerJournalEntryRecord record, string key) => record.Entry.Metadata.Tags?.GetValueOrDefault(key);

    private sealed record Fill(LedgerJournalEntryRecord Record, string? BrokerActivityId, decimal SignedQuantity, decimal Price, decimal? Commission, DateOnly Date)
    {
        private static readonly TimeZoneInfo ExchangeZone = TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone)
            ? zone : TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        public static Fill? Read(LedgerJournalEntryRecord record)
        {
            var quantity = Number(Tag(record, LedgerStatementTradeMetadata.QuantityTag) ?? Tag(record, "tradeFill.quantity"));
            var price = Number(Tag(record, LedgerStatementTradeMetadata.PriceTag));
            var side = Tag(record, LedgerStatementTradeMetadata.SideTag);
            if (quantity is not > 0m || price is not > 0m || side is not (LedgerStatementTradeMetadata.Buy or LedgerStatementTradeMetadata.Sell))
                return null;
            var id = Tag(record, "brokerActivityId")?.Trim();
            return new(record, string.IsNullOrEmpty(id) ? null : id, side == LedgerStatementTradeMetadata.Buy ? quantity.Value : -quantity.Value, price.Value,
                Number(Tag(record, "tradeFill.charges") ?? Tag(record, "tradeFill.commission")),
                // The journal date is a UTC date, which is already tomorrow for a late fill in New York.
                record.Entry.Metadata is { ActivityType: SecurityTradeIdentity.FillSource, EffectiveDate: { } exchangeDate }
                    ? exchangeDate : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(record.Entry.Timestamp, ExchangeZone).DateTime));
        }

        private static decimal? Number(string? text)
            => decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
