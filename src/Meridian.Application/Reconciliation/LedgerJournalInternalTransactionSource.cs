using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Reconciliation;

/// <summary>
/// Identifies the fund account and statement window an internal ledger-transaction population is
/// projected for. <paramref name="AccountLabel"/> is the label every projected record carries — the
/// run's external (custodian) account key, matching how the retained cash and position populations
/// are labeled. <paramref name="AccountAliases"/> are the identifiers a posted journal may be
/// stamped with for this account (the fund-account GUID, the account's ledger reference, the
/// external custodian key); a journal attributable to none of them is never projected.
/// </summary>
public sealed record InternalLedgerTransactionQuery(
    string AccountLabel,
    IReadOnlyList<string> AccountAliases,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string BaseCurrency)
{
    /// <summary>When present, journals must belong to this exact retained accounting authority.</summary>
    public StatementAccountingScope? AccountingScope { get; init; }
    /// <summary>Authorized fund account, distinct from the external display label.</summary>
    public Guid? FundAccountId { get; init; }
}

/// <summary>
/// Supplies the internal ledger-transaction population a statement run reconciles against. The
/// contract is fail-closed: when no journal source is composed, the account cannot be attributed,
/// or the period window is unusable, implementations return an empty list so the statement-run
/// matcher keeps classifying transaction breaks as informational
/// (<c>internal-transaction-population-unavailable</c>) instead of comparing against a fabricated book.
/// </summary>
public interface IInternalLedgerTransactionSource
{
    Task<IReadOnlyList<InternalLedgerTransaction>> GetTransactionsAsync(
        InternalLedgerTransactionQuery query,
        CancellationToken ct = default);
}

/// <summary>
/// Projects posted ledger journals into the custodian-visible internal transactions the
/// <see cref="StatementMatchingEngine"/> matches statement movements against. This is the
/// period-scoped journal→custodian-transaction projection the retained population provider's
/// remarks specify.
/// </summary>
/// <remarks>
/// Projection rules (conservative by design — a wrongly projected transaction would fabricate a
/// false match or a false internal-only break, both worse than the honest informational break):
/// <list type="bullet">
///   <item><b>Period scope:</b> journals are read via the tenant-scoped
///     <see cref="ILedgerJournalStore.QueryAsync"/> by accounting effective date, not posting
///     timestamp, so late-posted entries and reversal/rebook records effective inside the statement
///     window remain visible. Each entry's effective date
///     (<see cref="JournalEntryMetadata.EffectiveDate"/>, falling back to the posting timestamp) is
///     re-checked against the window so an out-of-period record a store streams anyway is never
///     projected. Governed intake additionally validates the retained fund/book/period binding,
///     queries that exact book and period, and excludes foreign-period records before reversal
///     filtering.</item>
///   <item><b>Account attribution:</b> only cash legs whose account-scoped
///     <c>FinancialAccountId</c> equals one of the query aliases are projected. An unscoped legacy
///     cash leg may inherit matching journal metadata or the journal's one unambiguous line-level
///     account scope. Unattributed or mixed-scope legacy cash legs fail closed.</item>
///   <item><b>Custodian visibility:</b> only entries that move cash project — at least one line on
///     a well-known cash asset account (<c>Cash</c> or a per-currency <c>Cash (XXX)</c>). Pure
///     internal postings (accrual declarations, fair-value marks, revaluations, period close,
///     depreciation) never move cash and are excluded structurally; known internal activity
///     classifications and period-close closing entries are excluded explicitly as well. Reversal
///     entries (<c>reversal.of</c> tag) and the entries they reverse are both excluded: the pair
///     nets to nothing internally, and if the custodian really executed the movement its statement
///     row still surfaces as an honest break.</item>
///   <item><b>Amount and currency:</b> the projected net amount is the requested account's cash
///     movement only (debits positive, credits negative), grouped per resolved cash currency — the
///     line's transaction-currency detail when present, else the <c>Cash (XXX)</c> denomination,
///     else the run's base currency (currency-blind legacy legs are assumed base-denominated).
///     Explicitly account-scoped cash legs belonging to another account are never netted into this
///     account's transaction. A multi-currency entry (an FX conversion) projects one record per
///     currency, mirroring the two movements a statement shows; a zero net movement in a currency
///     is skipped.</item>
///   <item><b>Type:</b> the canonical statement vocabulary (<c>trade</c>/<c>fee</c>/<c>dividend</c>/
///     <c>transaction</c>) is derived from the journal's activity classification when stamped, else
///     from its account shape (dividend accounts before instrument accounts, so a receivable
///     relief classifies as a dividend receipt).</item>
///   <item><b>Identity fields:</b> the external (FITID) id comes from
///     <see cref="JournalEntryMetadata.SettlementReference"/> or an <c>externalTransactionId</c>/
///     <c>fitid</c> tag; quantity and settlement date come from opt-in <c>quantity</c>/
///     <c>settlementDate</c> tags (invariant decimal / ISO date) and default to 0 and the trade
///     date — posting paths that carry them match exactly, others degrade to the engine's
///     candidate stage for operator review rather than fabricating identity.</item>
/// </list>
/// Every query failure — no composed store, a store without scoped-query support, an unavailable
/// database — degrades to the empty population (logged), never to a partial or fabricated one.
/// </remarks>
public sealed class LedgerJournalInternalTransactionSource(
    ILedgerJournalStore? journalStore = null,
    ILogger<LedgerJournalInternalTransactionSource>? logger = null)
    : IInternalLedgerTransactionSource
{
    private const string DefaultBaseCurrency = "USD";
    private const string ExternalTransactionIdTag = "externalTransactionId";
    private const string FitIdTag = "fitid";
    private const string QuantityTag = "quantity";
    private const string SettlementDateTag = "settlementDate";
    private const string TradeFillPriceTag = "tradeFill.price";

    /// <summary>
    /// Activity classifications stamped by internal-only posting paths (period close, valuation
    /// marks, depreciation schedules, accrual/revaluation engines). These never have a custodian
    /// counterpart even if a future posting path routed cash through them.
    /// </summary>
    private static readonly HashSet<string> InternalOnlyActivityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "period-close",
        "period-reopen",
        "fair-value-mark",
        "depreciation",
        "amortization",
        "accrual",
        "revaluation",
    };

    private static readonly HashSet<string> TradeActivityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "trade",
        "execution.trade-fill",
        LedgerStatementTradeMetadata.ActivityType,
        "buy",
        "sell",
        "short_sell",
        "cover_short",
    };

    private static readonly HashSet<string> FeeActivityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "fee",
        "commission",
        "execution.trade-commission",
        "execution.trade-fee",
    };

    /// <summary>Per-symbol instrument accounts whose movement marks the entry as a trade.</summary>
    private static readonly HashSet<string> TradeAccountNames = new(StringComparer.Ordinal)
    {
        "Securities",
        "Short Securities Payable",
        "Option Premium Asset",
        "Option Premium Liability",
        "Futures MTM Settlement",
    };

    private static readonly HashSet<string> DividendAccountNames = new(StringComparer.Ordinal)
    {
        "Dividend Income",
        "Dividend Expense",
        "Dividend Receivable",
    };

    public async Task<IReadOnlyList<InternalLedgerTransaction>> GetTransactionsAsync(
        InternalLedgerTransactionQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        // A projection needs a journal source, a usable statement window, and at least one account
        // identity to attribute journals by; otherwise fail closed to the empty population so the
        // informational break classification keeps operating.
        if (journalStore is null || query.PeriodEnd == default)
        {
            return [];
        }

        var periodStart = query.PeriodStart == default ? query.PeriodEnd : query.PeriodStart;
        if (periodStart > query.PeriodEnd)
        {
            return [];
        }

        var aliases = new HashSet<string>(
            query.AccountAliases.Where(static alias => !string.IsNullOrWhiteSpace(alias)).Select(static alias => alias.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (aliases.Count == 0)
        {
            return [];
        }

        IReadOnlyList<LedgerJournalEntryRecord> records;
        try
        {
            if (query.AccountingScope is { } scope)
            {
                if (string.IsNullOrWhiteSpace(scope.FundProfileId)
                    || scope.LedgerBookId == Guid.Empty
                    || scope.AccountingPeriodId == Guid.Empty
                    || scope.AsOfDate != query.PeriodEnd)
                {
                    return [];
                }

                var book = await journalStore.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false);
                var period = await journalStore.GetPeriodAsync(scope.AccountingPeriodId, ct).ConfigureAwait(false);
                if (book is null
                    || book.LedgerBookId != scope.LedgerBookId
                    || !string.Equals(book.FundProfileId.Trim(), scope.FundProfileId.Trim(), StringComparison.OrdinalIgnoreCase)
                    || book.AccountingBasis != AccountingBasisKindDto.Primary
                    || string.IsNullOrWhiteSpace(book.BaseCurrency)
                    || period is null
                    || period.PeriodId != scope.AccountingPeriodId
                    || period.LedgerBookId != scope.LedgerBookId
                    || period.StartDate != periodStart
                    || period.EndDate != query.PeriodEnd)
                {
                    return [];
                }

                // Currency-blind legacy cash legs inherit the retained book's denomination,
                // not the matcher's reporting currency.
                query = query with { BaseCurrency = book.BaseCurrency };
            }

            records = await journalStore.QueryAsync(
                    new LedgerJournalEntryQuery(
                        LedgerBookId: query.AccountingScope?.LedgerBookId,
                        PeriodId: query.AccountingScope?.AccountingPeriodId,
                        EffectiveFrom: periodStart,
                        EffectiveTo: query.PeriodEnd),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed to the empty transaction population only: the retained cash/position
            // populations must keep reconciling even when the journal store is unavailable or does
            // not support scoped queries.
            // AccountLabel can be a provider-side bank, brokerage, or IBAN identifier. Keep it and
            // the alias set out of diagnostics; the caller can correlate the failed reconciliation
            // run without copying sensitive account data into an application log.
            logger?.LogWarning(
                ex,
                "Failed to query posted journals for a reconciliation account; projecting an empty internal transaction population.");
            return [];
        }

        return Project(records ?? [], query, aliases, periodStart);
    }

    /// <summary>
    /// Projects journals the caller already read, under the same attribution and exclusion rules a
    /// comparison uses. Unlike <see cref="GetTransactionsAsync"/>, a failed read stays the caller's to handle.
    /// </summary>
    public static IReadOnlyList<InternalLedgerTransaction> ProjectPosted(
        IReadOnlyList<LedgerJournalEntryRecord> records, InternalLedgerTransactionQuery query)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(query);
        return Project(records, query, new HashSet<string>(query.AccountAliases, StringComparer.OrdinalIgnoreCase), query.PeriodStart);
    }

    private static IReadOnlyList<InternalLedgerTransaction> Project(
        IReadOnlyList<LedgerJournalEntryRecord> records,
        InternalLedgerTransactionQuery query,
        HashSet<string> aliases,
        DateOnly periodStart)
    {
        var scopedRecords = query.AccountingScope is { } scope
            ? records.Where(record => record.PeriodId == scope.AccountingPeriodId).ToArray()
            : records;
        var reversalExclusions = CollectReversalExclusions(scopedRecords);
        var baseCurrency = string.IsNullOrWhiteSpace(query.BaseCurrency)
            ? DefaultBaseCurrency
            : query.BaseCurrency.Trim().ToUpperInvariant();

        var transactions = new List<InternalLedgerTransaction>();
        var statementTrades = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in scopedRecords)
        {
            var entry = record.Entry;
            if (reversalExclusions.Contains(entry.JournalEntryId)
                || record.PostingKind == LedgerPostingKindDto.ClosingEntry
                || (entry.Metadata.ActivityType is { } activity && InternalOnlyActivityTypes.Contains(activity)))
            {
                continue;
            }

            // Conservative custodian-visibility rule: only postings that move cash have a statement
            // counterpart. Accrual declarations, valuation marks, and pure reclasses have no cash
            // line and are excluded structurally.
            var cashLines = SelectAccountCashLines(entry, aliases);
            if (cashLines.Length == 0)
            {
                continue;
            }

            var tradeDate = entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
            if (tradeDate < periodStart || tradeDate > query.PeriodEnd)
            {
                // Defensive re-check: never project an out-of-window record even if a store streams
                // one outside the requested bound (mirrors the position-snapshot ceiling check).
                continue;
            }

            var currencyGroups = cashLines
                .GroupBy(line => ResolveCashCurrency(line, baseCurrency), StringComparer.OrdinalIgnoreCase)
                .Select(group => (Currency: group.Key, NetAmount: group.Sum(SignedCashAmount),
                    Entries: group.Select(line => line.EntryId).Order().ToArray()))
                .Where(static group => group.NetAmount != 0m)
                .ToArray();
            if (currencyGroups.Length == 0)
            {
                continue;
            }

            // A transfer moves two bank accounts under two bank identities. Read this account's own.
            var transactionType = ResolveAccountTag(cashLines, entry.Metadata, BankMovementJournalSource.TransactionTypeTag)
                ?? ClassifyTransactionType(entry);
            var externalTransactionId = ResolveAccountTag(cashLines, entry.Metadata, ExternalTransactionIdTag)
                ?? ResolveExternalTransactionId(entry.Metadata);
            var settlementDate = ParseSettlementDate(ResolveAccountTag(cashLines, entry.Metadata, SettlementDateTag))
                ?? ResolveSettlementDate(entry.Metadata) ?? tradeDate;
            // Quantity only applies to a single-currency movement; an FX conversion's per-currency
            // legs carry no share count.
            var quantity = currencyGroups.Length == 1 ? ResolveQuantity(entry.Metadata) : 0m;
            var journalId = entry.JournalEntryId.ToString("D");

            foreach (var (currency, netAmount, entries) in currencyGroups)
            {
                var transactionId = currencyGroups.Length == 1
                    ? $"internal-txn:{query.AccountLabel}:{journalId}"
                    : $"internal-txn:{query.AccountLabel}:{journalId}:{currency}";
                // The ledger keeps some purchases as several lots with a journal each. The statement shows one trade.
                var statementTrade = currencyGroups.Length == 1 && entry.Metadata.ActivityType == LedgerStatementTradeMetadata.ActivityType
                    ? entry.Metadata.Tags?.GetValueOrDefault(LedgerStatementTradeMetadata.EventTag) : null;
                if (statementTrade is not null && statementTrades.TryGetValue(statementTrade, out var index))
                {
                    var first = transactions[index];
                    transactions[index] = first with
                    {
                        Quantity = first.Quantity + quantity,
                        NetAmount = first.NetAmount + netAmount,
                        LedgerEntryIds = [.. first.LedgerEntryIds, .. entries],
                        LedgerOperand = null
                    };
                    continue;
                }

                if (statementTrade is not null)
                    statementTrades.Add(statementTrade, transactions.Count);
                transactions.Add(new InternalLedgerTransaction(
                    transactionId,
                    externalTransactionId,
                    query.AccountLabel,
                    entry.Metadata.Symbol,
                    currency,
                    tradeDate,
                    settlementDate,
                    transactionType,
                    quantity,
                    netAmount,
                    $"internal:journal:{journalId}")
                {
                    LedgerEntryIds = entries,
                    LedgerOperand = ExactOperand(query, record, cashLines, currency, netAmount, entries),
                    // The execution consumer also stamps fill audit tags on commission journals.
                    // Only its single-currency share movement can use the retained execution price.
                    Price = transactionType == "trade" && currencyGroups.Length == 1 && quantity != 0m
                        ? ResolveTradeFillPrice(entry.Metadata)
                        : null
                });
            }
        }

        return transactions;
    }

    /// <summary>
    /// A reversal entry and the entry it reverses are both excluded: internally the pair nets to
    /// nothing, so neither side is a custodian-comparable movement. If the custodian actually
    /// executed the reversed movement, its statement row still surfaces as an honest break.
    /// </summary>
    private static HashSet<Guid> CollectReversalExclusions(IReadOnlyList<LedgerJournalEntryRecord> records)
    {
        var excluded = new HashSet<Guid>();
        foreach (var record in records)
        {
            if (record.Entry.Metadata.Tags is { } tags
                && tags.TryGetValue(LedgerJournalReversal.ReversalOfTag, out var reversedId)
                && Guid.TryParse(reversedId, out var originalJournalEntryId))
            {
                excluded.Add(originalJournalEntryId);
                excluded.Add(record.Entry.JournalEntryId);
            }
        }

        return excluded;
    }

    private static LedgerEntry[] SelectAccountCashLines(JournalEntry entry, HashSet<string> aliases)
    {
        var metadataBelongsToAccount = entry.Metadata.FinancialAccountId is { } metadataAccount
            && aliases.Contains(metadataAccount.Trim());

        // An unscoped legacy cash line may inherit one unambiguous journal/line scope. Explicitly
        // scoped cash lines never inherit: that is the critical distinction for cross-account
        // transfers, where netting every cash line would either erase the movement or contaminate
        // it with the other account's amount.
        var explicitLineAccounts = entry.Lines
            .Select(static line => line.Account.FinancialAccountId)
            .Where(static account => !string.IsNullOrWhiteSpace(account))
            .Select(static account => account!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unscopedCashBelongsToAccount = metadataBelongsToAccount
            || (entry.Metadata.FinancialAccountId is null
                && explicitLineAccounts.Length == 1
                && aliases.Contains(explicitLineAccounts[0]));

        return entry.Lines
            .Where(static line => LedgerCashAccounts.IsPostingChartCash(line.Account))
            .Where(line => line.Account.FinancialAccountId is { } lineAccount
                ? aliases.Contains(lineAccount.Trim())
                : unscopedCashBelongsToAccount)
            .ToArray();
    }

    private static StatementLedgerOperand? ExactOperand(InternalLedgerTransactionQuery query, LedgerJournalEntryRecord record,
        IReadOnlyList<LedgerEntry> cashLines, string currency, decimal amount, Guid[] entries)
    {
        if (query.AccountingScope is not { } scope || query.FundAccountId is not { } account || account == Guid.Empty
            || scope.LedgerBookId == Guid.Empty || scope.AccountingPeriodId != record.PeriodId
            || !Guid.TryParse(record.Entry.Metadata.LedgerBook, out var book) || book != scope.LedgerBookId
            || entries.Length == 0 || entries.Any(id => id == Guid.Empty) || entries.Distinct().Count() != entries.Length)
            return null;
        // The existing comparison intentionally accepts mapped aliases and functional fallback.
        // Those operands remain comparable, but cannot establish exact native line lineage here.
        var entryIds = entries.ToHashSet();
        var lines = cashLines.Where(line => entryIds.Contains(line.EntryId)).ToArray();
        if (lines.Length != entries.Length || lines.Any(line => !Guid.TryParse(line.Account.FinancialAccountId, out var owner)
            || owner != account || line.Currency?.TransactionCurrency != currency))
            return null;
        return new(book, record.PeriodId, account, record.Entry.JournalEntryId, entries, currency,
            amount.ToString(CultureInfo.InvariantCulture));
    }

    private static string ResolveCashCurrency(LedgerEntry line, string baseCurrency)
    {
        if (line.Currency is { } currency)
        {
            return currency.TransactionCurrency;
        }

        // Per-currency cash accounts carry their denomination as the account symbol ("Cash (EUR)").
        if (line.Account.Symbol is { } symbol && !string.IsNullOrWhiteSpace(symbol))
        {
            return symbol.Trim().ToUpperInvariant();
        }

        // Currency-blind legacy legs post functional amounts; assume the run's base currency.
        return baseCurrency;
    }

    /// <summary>Net cash movement of one line: debits (cash in) positive, credits (cash out) negative.</summary>
    private static decimal SignedCashAmount(LedgerEntry line)
    {
        if (line.Currency is { } currency)
        {
            return currency.IsDebit ? currency.TransactionDebit : -currency.TransactionCredit;
        }

        return line.Debit - line.Credit;
    }

    /// <summary>
    /// Maps the journal onto the canonical statement activity vocabulary ("trade"/"fee"/"dividend"/
    /// "transaction") the matching engine compares transaction types with. Dividend accounts are
    /// checked before instrument accounts so a receivable relief (Dr Cash / Cr Dividend Receivable)
    /// classifies as a dividend receipt rather than a trade.
    /// </summary>
    private static string ClassifyTransactionType(JournalEntry entry)
    {
        // A journal prepared from a verified bank line retains that line's own type. Account shape
        // cannot tell interest from a fee or another receipt.
        if (entry.Metadata.Tags is { } tags
            && tags.TryGetValue(BankMovementJournalSource.TransactionTypeTag, out var statementType)
            && !string.IsNullOrWhiteSpace(statementType))
        {
            return statementType.Trim();
        }

        if (entry.Metadata.ActivityType is { } activity)
        {
            if (TradeActivityTypes.Contains(activity))
            {
                return "trade";
            }

            if (FeeActivityTypes.Contains(activity))
            {
                return "fee";
            }

            if (activity.Equals("dividend", StringComparison.OrdinalIgnoreCase))
            {
                return "dividend";
            }
        }

        if (entry.Lines.Any(static line => DividendAccountNames.Contains(line.Account.Name)))
        {
            return "dividend";
        }

        if (entry.Lines.Any(static line => TradeAccountNames.Contains(line.Account.Name)))
        {
            return "trade";
        }

        if (entry.Lines.Any(static line => line.Account.AccountType == LedgerAccountType.Expense))
        {
            return "fee";
        }

        return "transaction";
    }

    private static string? ResolveExternalTransactionId(JournalEntryMetadata metadata)
    {
        if (metadata.Tags is { } source && source.TryGetValue("brokerActivityId", out var activityId)
            && !string.IsNullOrWhiteSpace(activityId))
            return activityId.Trim();

        if (!string.IsNullOrWhiteSpace(metadata.SettlementReference))
        {
            return metadata.SettlementReference;
        }

        if (metadata.Tags is { } tags && tags.TryGetValue(ExternalTransactionIdTag, out var externalId)
            && !string.IsNullOrWhiteSpace(externalId)
            && !(metadata.FillId is { } fillId && Guid.TryParse(externalId, out var candidate) && candidate == fillId))
        {
            return externalId.Trim();
        }

        return metadata.Tags is { } retained && retained.TryGetValue(FitIdTag, out var fitId)
            && !string.IsNullOrWhiteSpace(fitId) ? fitId.Trim() : null;
    }

    private static decimal ResolveQuantity(JournalEntryMetadata metadata)
    {
        if (metadata.Tags is not { } tags || !tags.TryGetValue(QuantityTag, out var text) ||
            !decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var quantity))
            return 0m;
        // Lot postings retain magnitudes. Statement reconciliation compares signed trade quantities.
        return metadata.ActivityType is LedgerStatementTradeMetadata.ActivityType or "trade-fill" or SecurityTradeIdentity.FillSource &&
            tags.GetValueOrDefault(LedgerStatementTradeMetadata.SideTag) == LedgerStatementTradeMetadata.Sell
            ? -Math.Abs(quantity) : quantity;
    }

    private static decimal? ResolveTradeFillPrice(JournalEntryMetadata metadata) =>
        metadata.Tags is { } tags
            && tags.TryGetValue(TradeFillPriceTag, out var priceText)
            && decimal.TryParse(priceText, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var price)
            && price > 0m
        ? price
        : null;

    private static DateOnly? ResolveSettlementDate(JournalEntryMetadata metadata) =>
        metadata.Tags is { } tags
            && tags.TryGetValue(SettlementDateTag, out var settlementText)
        ? ParseSettlementDate(settlementText)
        : null;

    private static DateOnly? ParseSettlementDate(string? text) =>
        DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? ResolveAccountTag(LedgerEntry[] cashLines, JournalEntryMetadata metadata, string name) =>
        metadata.Tags is { } tags
            && cashLines.Select(static line => line.Account.FinancialAccountId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() is [{ } account]
            && Guid.TryParse(account, out var accountId)
            && tags.TryGetValue(BankMovementJournalSource.AccountTag(accountId, name), out var value)
            && !string.IsNullOrWhiteSpace(value)
        ? value.Trim()
        : null;
}
