using System.Globalization;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Integrations;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.MonthClose;

/// <summary>
/// Compares what the ledger holds for one account at a month end with the accepted statement: cash, and the
/// quantity of every security. The ledger side comes from posted journals and lots only, so a statement is never
/// compared with itself.
/// </summary>
public sealed class StatementAgreementService(
    ILedgerJournalStore journals, IAccountQueryService accounts, ISecurityResolver resolver)
{
    // A month can end on a weekend or holiday, and some statements are then dated the last business day.
    private const int MaxDaysBeforeMonthEnd = 4;

    /// <param name="trades">The statement trades of the month, which tell when each one settles.</param>
    public async Task<LedgerMonthCloseCheckDto> CompareAsync(LedgerBookDto book, AccountSummaryDto account, DateOnly monthEnd,
        PostedAccountOpening? opening, IReadOnlyList<LedgerStatementTradeDto> trades, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(trades);
        if (await StatedAsync(account, monthEnd, ct).ConfigureAwait(false) is not { } stated)
            return Result(LedgerMonthCloseCheckStatus.Open, $"No accepted statement gives the balance at {Date(monthEnd)}, so the books cannot be compared with it.");
        if (!Same(stated.Currency, book.BaseCurrency))
            return Result(LedgerMonthCloseCheckStatus.NotChecked, $"The statement is in {stated.Currency} and the book is kept in {book.BaseCurrency}, so they cannot be compared.");

        var key = account.AccountId.ToString("D");
        var posted = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, EffectiveTo: stated.Date)
        {
            FinancialAccountIds = [key]
        }, ct).ConfigureAwait(false);
        var differences = new List<string>();
        var unread = new List<string>();
        var notes = new List<string>();

        var cash = posted.SelectMany(static record => record.Entry.Lines)
            .Where(line => LedgerCashAccounts.IsPostingChartCash(line.Account) && Same(line.Account.FinancialAccountId, key))
            .Sum(static line => line.Debit - line.Credit);
        // The books use the trade date. A statement may show cash that leaves out trades not yet settled.
        var unsettled = trades.Where(trade => trade.Status is LedgerStatementTradeStatus.Posted or LedgerStatementTradeStatus.MatchedToOrder
                && trade.TradeDate <= stated.Date && trade.SettlementDate > stated.Date && trade.NetCash is not null)
            .Sum(static trade => (trade.Side == LedgerStatementTradeSide.Buy ? -1m : 1m) * Number(trade.NetCash!));
        if (cash != stated.Cash && unsettled != 0m && cash - unsettled == stated.Cash)
            notes.Add($"The statement's cash leaves out {Text(Math.Abs(unsettled))} {book.BaseCurrency} of trades that settle after {Date(stated.Date)}.");
        else if (cash != stated.Cash)
            differences.Add($"Cash: the books hold {Text(cash)} {book.BaseCurrency} and the statement {Text(stated.Cash)}, a difference of {Text(cash - stated.Cash)}.");

        if (stated.Positions is { } positions)
            await CompareQuantitiesAsync(book, key, stated.Date, positions, opening, posted, differences, unread, ct).ConfigureAwait(false);
        else if (account.AccountType != AccountTypeDto.Bank)
            unread.Add($"The positions accepted for {Date(stated.Date)} do not belong to the same statement as its cash, so quantities were not compared.");

        var note = notes.Count > 0 ? " " + notes[0] : string.Empty;
        if (differences.Count > 0)
            return Result(LedgerMonthCloseCheckStatus.Open, $"The books differ from the statement of {Date(stated.Date)}.{note}", [.. differences, .. unread]);
        return unread.Count > 0
            ? Result(LedgerMonthCloseCheckStatus.NotChecked, $"The books could not be fully compared with the statement of {Date(stated.Date)}.{note}", unread)
            : Result(LedgerMonthCloseCheckStatus.Done, stated.Positions is null
                ? $"The books agree with the closing cash of the statement of {Date(stated.Date)}.{note}"
                : $"The books agree with the cash and every quantity on the statement of {Date(stated.Date)}.{note}");
    }

    private async Task<Stated?> StatedAsync(AccountSummaryDto account, DateOnly monthEnd, CancellationToken ct)
    {
        var from = monthEnd.AddDays(-MaxDaysBeforeMonthEnd);
        var balance = (await accounts.GetBalanceTimelineAsync(account.AccountId, from, monthEnd, ct).ConfigureAwait(false))
            .Where(row => StatementBalanceSource.IsStatement(row.Source) && row.AsOfDate >= from && row.AsOfDate <= monthEnd)
            .OrderByDescending(static row => row.AsOfDate).ThenByDescending(static row => row.RecordedAt).FirstOrDefault();
        if (balance is not null)
        {
            var snapshot = await accounts.GetCustodianSnapshotAsync(account.AccountId, balance.AsOfDate, ct: ct).ConfigureAwait(false);
            // The positions and the cash must come from the same import.
            var matched = snapshot?.Batch is { Authority: { IsAccepted: true, IsFullSnapshot: true } authority } batch && batch.AsOfDate == balance.AsOfDate
                && authority.SourceEvidenceId == StatementBalanceSource.EvidenceFor(balance.ExternalReference);
            return new(balance.AsOfDate, balance.Currency, balance.CashBalance, matched ? snapshot!.Lines : null);
        }

        if (account.AccountType != AccountTypeDto.Bank)
            return null;
        var lines = (await accounts.GetBankStatementLinesAsync(account.AccountId, null, monthEnd, ct).ConfigureAwait(false))
            .Where(line => line.IsTransactionFeed != true && (line.StatementAsOfDate ?? line.TransactionDate) <= monthEnd).ToArray();
        return lines.Length > 0 && lines.Max(static line => line.StatementAsOfDate ?? line.TransactionDate) is var date && date >= from
            && BankStatementClosingBalanceAuthority.SelectClosingBalance(lines, account.BaseCurrency) is { } closing
                ? new(date, account.BaseCurrency, closing, null) : null;
    }

    private async Task CompareQuantitiesAsync(LedgerBookDto book, string key, DateOnly date, IReadOnlyList<CustodianPositionLineDto> positions,
        PostedAccountOpening? opening, IReadOnlyList<LedgerJournalEntryRecord> posted, List<string> differences, List<string> unread, CancellationToken ct)
    {
        var identities = await ExchangeIdentityResolver.ResolveAsync(resolver, ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent,
            positions.Where(static line => line.SecurityId is null && line.Quantity != 0m).Select(line => (Kind(line.IdentifierType), (string?)line.Identifier, date)), ct).ConfigureAwait(false);
        var stated = positions.Where(static line => line.Quantity != 0m)
            .Select(line => (Id: line.SecurityId ?? identities.SecurityId(Kind(line.IdentifierType), line.Identifier, date), line.Identifier,
                Quantity: line.IsShort ? -Math.Abs(line.Quantity) : line.Quantity)).ToList();

        // Every security the account ever carried here, so one that was sold in full is checked at zero.
        var carried = posted.SelectMany(static record => record.Entry.Lines, static (record, line) => (Record: record, Line: line))
            .Where(row => row.Line.Account.Name == LedgerAccounts.SecuritiesAccountName && Same(row.Line.Account.FinancialAccountId, key))
            .GroupBy(static row => row.Line.Account.SecurityId?.ToString("N") ?? row.Line.Account.Symbol?.Trim().ToUpperInvariant() ?? string.Empty, StringComparer.Ordinal);
        foreach (var group in carried.OrderBy(static group => group.First().Line.Account.Symbol, StringComparer.Ordinal))
        {
            var id = group.First().Line.Account.SecurityId;
            var symbol = group.First().Line.Account.Symbol?.Trim() ?? "A security without a symbol";
            bool Is((Guid? Id, string Identifier, decimal Quantity) row) => row.Id is { } known && id is not null ? known == id
                : StatementHoldingValuation.CanonicalSymbol(row.Identifier) == StatementHoldingValuation.CanonicalSymbol(symbol);
            var onStatement = stated.Where(Is).Sum(static row => row.Quantity);
            stated.RemoveAll(Is);
            var held = await HeldAsync(book.LedgerBookId, key, id, date, opening, [.. group], ct).ConfigureAwait(false);
            if (held is null)
                unread.Add($"{symbol}: the quantity the books held on {Date(date)} could not be read. The statement shows {Text(onStatement)}.");
            else if (held != onStatement)
                differences.Add($"{symbol}: the books hold {Text(held.Value)} and the statement {Text(onStatement)}.");
        }

        differences.AddRange(stated.GroupBy(static row => row.Id?.ToString("N") ?? StatementHoldingValuation.CanonicalSymbol(row.Identifier), StringComparer.Ordinal)
            .Select(static group => (group.First().Identifier, Quantity: group.Sum(static row => row.Quantity))).Where(static row => row.Quantity != 0m)
            .Select(static row => $"{row.Identifier.Trim()}: the books hold none and the statement {Text(row.Quantity)}."));
    }

    /// <summary>Null when the ledger cannot prove the quantity for that day. It is never assumed.</summary>
    private async Task<decimal?> HeldAsync(Guid bookId, string key, Guid? securityId, DateOnly date, PostedAccountOpening? opening,
        IReadOnlyList<(LedgerJournalEntryRecord Record, LedgerEntry Line)> carried, CancellationToken ct)
    {
        var records = carried.Select(static row => row.Record).DistinctBy(static record => record.Entry.JournalEntryId).ToArray();
        if (records.Any(StatementTradeLedger.IsOrderFill))
        {
            // Order fills keep their lots outside the ledger, so their own quantities are added to the opening.
            var known = records.All(static record => record.RuleId == LedgerAccountOpeningMetadata.RuleId || StatementTradeLedger.IsOrderFill(record));
            var fills = records.Where(StatementTradeLedger.IsOrderFill).Select(SignedQuantity).ToArray();
            return !known || fills.Any(static fill => fill is null) ? null
                : fills.Sum(static fill => fill!.Value) + (opening?.Lots.Where(lot => lot.SecurityId == securityId).Sum(static lot => lot.Quantity) ?? 0m);
        }

        var positions = carried.Select(static row => row.Line.Dimensions?.PositionId).Distinct().ToArray();
        if (securityId is not { } security || positions.Any(static position => position is null))
            return null;
        var held = 0m;
        foreach (var position in positions)
        {
            try
            {
                held += (await journals.ListOpenTaxLotsByAssetScopeAsync(bookId, security, position!.Value, date, ct).ConfigureAwait(false))
                    .Where(lot => Same(lot.Account.FinancialAccountId, key)).Sum(static lot => lot.OpenQuantity);
            }
            catch (Exception ex) when (ex is LedgerValidationException or InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }
        return held;
    }

    private static decimal? SignedQuantity(LedgerJournalEntryRecord record)
    {
        var tags = record.Entry.Metadata.Tags;
        return decimal.TryParse(tags?.GetValueOrDefault(LedgerStatementTradeMetadata.QuantityTag), NumberStyles.Number, CultureInfo.InvariantCulture, out var quantity) && quantity > 0m
            ? tags!.GetValueOrDefault(LedgerStatementTradeMetadata.SideTag) switch
            {
                LedgerStatementTradeMetadata.Buy => quantity,
                LedgerStatementTradeMetadata.Sell => -quantity,
                _ => null
            } : null;
    }

    private static LedgerMonthCloseCheckDto Result(LedgerMonthCloseCheckStatus status, string summary, IReadOnlyList<string>? items = null)
        => new(LedgerMonthCloseCheckKeys.Agreement, status, summary, items?.Count ?? 0, items ?? []);

    // Statements call an exchange ticker a symbol.
    private static string? Kind(string? type) => Same(type, "Symbol") ? nameof(SecurityIdentifierKind.Ticker) : type;
    private static string Text(decimal value) => AccountOpeningReview.Text(value);
    private static decimal Number(string text) => decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture);
    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool Same(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record Stated(DateOnly Date, string Currency, decimal Cash, IReadOnlyList<CustodianPositionLineDto>? Positions);
}
