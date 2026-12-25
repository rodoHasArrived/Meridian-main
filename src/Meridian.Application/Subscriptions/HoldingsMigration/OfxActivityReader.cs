using System.Globalization;
using System.Text;
using Meridian.FinancialOperations.FileExchange;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;
using Fields = Meridian.Application.Subscriptions.HoldingsMigration.AccountActivitySchema;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Reads the transactions of an OFX/QFX statement (1.x SGML or 2.x XML) as an activity table, so the
/// mapping profile, financial checks, register and rejections are the ones used for delimited files.
/// <para>Column names are fixed. The activity type is the OFX transaction with its subtype
/// (<c>BUY</c>, <c>INCOME.DIV</c>, <c>BANK.XFER.OUT</c>); the profile maps each code, and an unmapped one
/// rejects its row. Balances and positions are not activity and are only counted in a note.</para>
/// </summary>
internal static class OfxActivityReader
{
    private const string Code = "ofx_transaction";
    private const string Description = "description";

    public static readonly IReadOnlyList<string> Columns =
    [
        Fields.ActivityType, Fields.AccountId, Fields.TradeDate, Fields.SettlementDate, Fields.InstrumentIdType, Fields.InstrumentId,
        Fields.Quantity, Fields.Price, Fields.GrossAmount, Fields.Fees, Fields.NetCashAmount, Fields.Currency,
        Fields.SourceTransactionId, Fields.SplitFrom, Fields.SplitTo
    ];

    private static readonly IReadOnlyList<string> Headers = [.. Columns, Code, Description];

    /// <summary>Investment transactions the statement connector does not read. Listed so none is skipped silently.</summary>
    private static readonly HashSet<string> OtherTransactions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SPLIT", "TRANSFER", "INVEXPENSE", "MARGININTEREST", "RETOFCAP", "JRNLFUND", "JRNLSEC", "CLOSUREOPT"
    };

    /// <summary>Charges OFX includes in the total of a trade.</summary>
    private static readonly string[] TradeCharges = ["COMMISSION", "TAXES", "FEES", "LOAD"];

    public static bool IsOfx(byte[] content)
        => OfxDocumentParser.LooksLikeOfx(Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 512)));

    public static ExchangeTable Read(byte[] content, ExchangeCellConventions conventions, int maxRows)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return ExchangeTable.Failed(ExchangeSourceFormat.Ofx, new(null, null, "InvalidEncoding",
                "The OFX file must be UTF-8 text; ask the source for a UTF-8 export."));
        }
        var limits = StatementIngressLimits.Default;
        var document = OfxDocumentParser.Parse(text, limits.MaxDocumentEntries, limits.MaxNestingDepth, limits.MaxParseNodes, out var bound, OtherTransactions);
        if (bound != OfxParseBound.None)
            return ExchangeTable.Failed(ExchangeSourceFormat.Ofx, new(null, null, "OfxTooLarge",
                $"The OFX file is too large or too deeply nested to read safely ({bound}); export a shorter period."));

        var rows = new List<ExchangeTableRow>();
        var notActivity = 0;
        foreach (var entry in document.Entries)
        {
            var aggregate = entry[OfxDocumentParser.AggregateColumn];
            if (aggregate == "LEDGERBAL" || aggregate.StartsWith("POS", StringComparison.Ordinal))
            {
                notActivity++;
                continue;
            }
            if (rows.Count >= maxRows)
                return new(ExchangeSourceFormat.Ofx, null, 0, Headers, rows, rows.Count + 1, []);
            rows.AddRange(new Transaction(entry, aggregate, conventions).Rows(rows.Count + 1));
        }
        List<ExchangeTableIssue> notes = [new(null, null, "OfxTransactionNumbers", "The file is OFX. Row numbers count its transactions in file order; a reinvestment is two rows.")];
        if (notActivity > 0)
            notes.Add(new(null, null, "OfxHoldingsNotRead", $"{notActivity} balances and positions are not activity and were not read."));
        return new(ExchangeSourceFormat.Ofx, null, 0, Headers, rows, null, notes);
    }

    private sealed class Transaction(IReadOnlyDictionary<string, string> entry, string aggregate, ExchangeCellConventions conventions)
    {
        public IEnumerable<ExchangeTableRow> Rows(int number)
        {
            var id = Tag("FITID");
            var trade = Date("DTTRADE");
            var settled = Date("DTSETTLE");
            var total = Amount("TOTAL");
            switch (aggregate)
            {
                case "STMTTRN":
                    {
                        // The posting date is the day the cash moved, so it is both dates.
                        var posted = Date("DTPOSTED");
                        var amount = Amount("TRNAMT");
                        var type = Tag("TRNTYPE").ToUpperInvariant();
                        yield return Row(number, $"BANK.{type}.{(amount < 0m ? "OUT" : "IN")}", id, posted, posted, net: Text("TRNAMT"),
                            gross: type is "INT" or "DIV" && amount is { } a ? Text(Math.Abs(a)) : "");
                        break;
                    }
                case "INCOME":
                    yield return Row(number, $"INCOME.{Tag("INCOMETYPE").ToUpperInvariant()}", id, trade, settled, net: Text("TOTAL"),
                        gross: total is { } income ? Text(Math.Abs(income)) : "");
                    break;
                case "REINVEST":
                    {
                        // One OFX transaction is income received and the purchase it paid for; together they move no cash.
                        var amount = total is { } t ? Math.Abs(t) : (decimal?)null;
                        yield return Row(number, $"INCOME.{Tag("INCOMETYPE").ToUpperInvariant()}", id + ":income", trade, settled,
                            net: amount is { } cash ? Text(cash) : "", gross: amount is { } earned ? Text(earned) : "");
                        yield return Trade(number + 1, "BUY", id + ":buy", trade, settled, buys: true, -amount);
                        break;
                    }
                case "SPLIT":
                    {
                        var before = Amount("OLDUNITS");
                        var after = Amount("NEWUNITS");
                        yield return Row(number, "SPLIT", id, trade, settled, quantity: before is not null && after is not null ? Text(after.Value - before.Value) : "",
                            splitFrom: Text("DENOMINATOR"), splitTo: Text("NUMERATOR"));
                        if (Amount("FRACCASH") is { } fraction and not 0m)
                            yield return Row(number + 1, "SPLIT.FRACCASH", id + ":fraction", trade, settled, net: Text(fraction));
                        break;
                    }
                case "TRANSFER":
                    yield return Row(number, $"TRANSFER.{Tag("TFERACTION").ToUpperInvariant()}", id, trade, settled, quantity: Text("UNITS"));
                    break;
                case "INVEXPENSE" or "MARGININTEREST" or "RETOFCAP":
                    yield return Row(number, aggregate, id, trade, settled, net: Text("TOTAL"));
                    break;
                case var _ when aggregate.StartsWith("BUY", StringComparison.Ordinal) || aggregate == "INVBUY":
                    yield return Trade(number, Subtype("BUY", "BUYTYPE", "OPTBUYTYPE"), id, trade, settled, buys: true, total);
                    break;
                case var _ when aggregate.StartsWith("SELL", StringComparison.Ordinal) || aggregate == "INVSELL":
                    yield return Trade(number, Subtype("SELL", "SELLTYPE", "OPTSELLTYPE"), id, trade, settled, buys: false, total);
                    break;
                default:
                    yield return Row(number, aggregate, id, trade, settled, quantity: Text("UNITS"), net: Text("TOTAL"));
                    break;
            }
        }

        private ExchangeTableRow Trade(int number, string code, string id, string trade, string settled, bool buys, decimal? total)
        {
            var stated = TradeCharges.Where(tag => Tag(tag).Length > 0).Select(Amount).ToArray();
            var charges = stated.Length == 0 || stated.Contains(null) ? null : stated.Sum();
            // OFX states the total and the charges inside it. An unreadable charge leaves the gross empty, which rejects the row.
            var gross = total is { } t && !stated.Contains(null) ? Math.Abs(t) - (buys ? 1 : -1) * (charges ?? 0m) : (decimal?)null;
            return Row(number, code, id, trade, settled, quantity: Text("UNITS"), price: Text("UNITPRICE"), gross: gross is { } g ? Text(g) : "",
                fees: charges is { } c ? Text(c) : "", net: total is { } net ? Text(net) : Tag("TOTAL"));
        }

        /// <summary>A short sale or a cover is not a plain trade, so it keeps its own code for the profile to decide.</summary>
        private string Subtype(string plain, params string[] tags)
        {
            var subtype = tags.Select(Tag).FirstOrDefault(value => value.Length > 0)?.ToUpperInvariant();
            return subtype is null || subtype == plain ? plain : $"{plain}.{subtype}";
        }

        private ExchangeTableRow Row(int number, string code, string id, string trade, string settled, string quantity = "", string price = "",
            string gross = "", string fees = "", string net = "", string splitFrom = "", string splitTo = "")
            => new(number,
                [
                    code, Tag(OfxDocumentParser.StatementAccountColumn), trade, settled, Tag("UNIQUEIDTYPE"), Tag("UNIQUEID"), quantity, price, gross, fees, net,
                    Tag("CURSYM"), id is ":income" or ":buy" or ":fraction" ? "" : id, splitFrom, splitTo, aggregate,
                    string.Join(' ', new[] { Tag("NAME"), Tag("MEMO") }.Where(value => value.Length > 0))
                ], null, Problems(number));

        /// <summary>Content the activity contract cannot carry. The row is rejected instead of imported without it.</summary>
        private List<ExchangeTableIssue>? Problems(int number)
        {
            var problems = new List<ExchangeTableIssue>();
            void Add(string tag, string code, string message) => problems.Add(new(number, tag, code, message));
            if (Tag("CORRECTFITID").Length > 0)
                Add("CORRECTFITID", "OfxCorrection", $"The transaction corrects '{Tag("CORRECTFITID")}' ({Tag("CORRECTACTION")}). Submit the correction as a higher source revision, or cancel the original in the register.");
            if (Tag("CURRATE").Length > 0 && !string.Equals(Tag("CURSYM"), Tag("CURDEF"), StringComparison.OrdinalIgnoreCase))
                Add("CURRATE", "OfxCurrencyConversion", $"The transaction is converted between {Tag("CURSYM")} and {Tag("CURDEF")}; one activity row states one currency and is never converted.");
            foreach (var tag in new[] { "ACCRDINT", "WITHHOLDING", "STATEWITHHOLDING", "PENALTY" })
                if (Tag(tag).Length > 0 && Amount(tag) != 0m)
                    Add(tag, "OfxComponentNotSplit", $"The transaction states {tag} {Tag(tag)}. OFX does not say reliably how it relates to the total; import this transaction from a file that states its components.");
            return problems.Count == 0 ? null : problems;
        }

        private string Tag(string name) => entry.TryGetValue(name, out var value) ? value.Trim() : "";

        /// <summary>OFX writes a plain number with a point or a comma as its decimal mark, never a grouping mark.</summary>
        private decimal? Amount(string tag)
            => decimal.TryParse(Tag(tag).Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                ? number : null;

        /// <summary>A readable number under the profile's convention; anything else unchanged, for the stager to reject.</summary>
        private string Text(string tag) => Amount(tag) is { } number ? Text(number) : Tag(tag);

        private string Text(decimal number)
        {
            var text = number.ToString(CultureInfo.InvariantCulture);
            return conventions.CommaDecimal ? text.Replace('.', ',') : text;
        }

        private string Date(string tag)
            => DateOnly.TryParseExact(Tag(tag), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString(conventions.DateFormat, CultureInfo.InvariantCulture) : Tag(tag);
    }
}
