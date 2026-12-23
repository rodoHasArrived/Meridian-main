using System.Text;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;

/// <summary>
/// Tolerant OFX parser covering both OFX 1.x (SGML, unclosed leaf tags) and OFX 2.x (XML).
/// Aggregates of interest — bank transactions, ledger balances, investment buys/sells, and
/// investment positions — are flattened into per-entry tag dictionaries ("pseudo-columns")
/// so the same declarative mapping profiles used for CSV apply to OFX statements.
/// </summary>
public static class OfxDocumentParser
{
    /// <summary>Pseudo-column carrying the aggregate name (STMTTRN, INVBUY, POSSTOCK, ...).</summary>
    public const string AggregateColumn = "AGGREGATE";

    /// <summary>
    /// The account of the containing statement. Added only when the caller names additional entries, because
    /// a transfer also names the other account, which leaves <c>ACCTID</c> empty as contradictory evidence.
    /// </summary>
    public const string StatementAccountColumn = "STATEMENTACCTID";

    private static readonly HashSet<string> WrapperAggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "STMTTRN",
        "LEDGERBAL",
        "BUYSTOCK", "SELLSTOCK", "BUYMF", "SELLMF", "BUYDEBT", "SELLDEBT", "BUYOPT", "SELLOPT", "BUYOTHER", "SELLOTHER",
        "INCOME", "REINVEST",
        "POSSTOCK", "POSMF", "POSDEBT", "POSOPT", "POSOTHER"
    };

    /// <summary>
    /// INVBUY/INVSELL are wrapped by BUYSTOCK/SELLSTOCK/... in spec-compliant files (where
    /// they are detail of the wrapper entry), but some exporters emit them bare — then each
    /// is its own entry.
    /// </summary>
    private static readonly HashSet<string> DetailAggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "INVBUY", "INVSELL"
    };

    // Keep empty numeric leaves visible to row validation instead of losing them as empty aggregates.
    private static readonly HashSet<string> NumericTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "UNITS", "UNITPRICE", "TRNAMT", "TOTAL", "BALAMT", "MKTVAL", "COMMISSION", "FEES"
    };

    /// <summary>Tags that carry OFX timestamps and are normalized to their date component.</summary>
    private static readonly HashSet<string> DateTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "DTPOSTED", "DTTRADE", "DTSETTLE", "DTASOF", "DTAVAIL", "DTUSER", "DTPRICEASOF"
    };

    public static bool LooksLikeOfx(string content)
    {
        var head = content.Length > 512 ? content[..512] : content;
        return head.Contains("OFXHEADER", StringComparison.OrdinalIgnoreCase)
            || head.Contains("<OFX>", StringComparison.OrdinalIgnoreCase)
            || head.Contains("<OFX ", StringComparison.OrdinalIgnoreCase);
    }

    public static OfxDocument Parse(string content) =>
        Parse(content, int.MaxValue, int.MaxValue, int.MaxValue, out _);

    /// <summary>
    /// Parses an OFX document, refusing one that exceeds the ingress bounds instead of building it first.
    /// </summary>
    /// <remarks>
    /// Three bounds, because the parse has two allocation phases and a check after the second cannot undo
    /// the first. <paramref name="maxDepth"/> caps aggregate nesting, which also caps the recursion in
    /// <see cref="CollectEntries"/>: without it a deeply nested document overflows the stack, which no
    /// caller can catch. <paramref name="maxEntries"/> stops entry discovery at the bound.
    /// <paramref name="maxNodes"/> caps everything the parse retains - aggregates and leaf values alike -
    /// because entries are built from the node tree, so the tree is complete before any entry exists to
    /// count. It is passed in as an absolute figure rather than derived from
    /// <paramref name="maxEntries"/>: an earlier form multiplied the record allowance, which tied a
    /// memory ceiling to an unrelated knob and, at the default allowance, put the cap above the node
    /// count the document byte limit can produce at all - a bound that cannot be reached is not a bound.
    /// </remarks>
    public static OfxDocument Parse(
        string content,
        int maxEntries,
        int maxDepth,
        int maxNodes,
        out OfxParseBound bound,
        IReadOnlySet<string>? additionalEntries = null)
    {
        bound = OfxParseBound.None;
        var nodes = 0;
        var entryCount = 0;
        var statementCount = 0;
        var root = new OfxNode("OFX-ROOT", null);
        var stack = new Stack<OfxNode>();
        stack.Push(root);

        var body = SkipSgmlHeader(content);
        var index = 0;
        while (index < body.Length)
        {
            var open = body.IndexOf('<', index);
            if (open < 0)
            {
                break;
            }

            var close = body.IndexOf('>', open + 1);
            if (close < 0)
            {
                break;
            }

            var rawTag = body[(open + 1)..close].Trim();
            index = close + 1;
            if (rawTag.Length == 0 || rawTag[0] is '?' or '!')
            {
                continue;
            }

            if (rawTag[0] == '/')
            {
                var closingName = NormalizeTagName(rawTag[1..]);
                // Tolerant close: pop to the matching open aggregate if present; otherwise
                // it closed an SGML leaf and there is nothing on the stack to unwind.
                if (stack.Any(node => string.Equals(node.Name, closingName, StringComparison.OrdinalIgnoreCase)))
                {
                    while (stack.Count > 1 && !string.Equals(stack.Peek().Name, closingName, StringComparison.OrdinalIgnoreCase))
                    {
                        stack.Pop();
                    }

                    if (stack.Count > 1)
                    {
                        stack.Pop();
                    }
                }

                continue;
            }

            var selfClosing = rawTag.EndsWith("/", StringComparison.Ordinal);
            var name = NormalizeTagName(selfClosing ? rawTag[..^1] : rawTag);
            if (name is "STMTRS" or "CCSTMTRS" or "INVSTMTRS")
                statementCount++;
            var valueEnd = body.IndexOf('<', index);
            var value = selfClosing ? string.Empty : (valueEnd < 0 ? body[index..] : body[index..valueEnd]).Trim();
            if (value.Length > 0 || name is "CURSYM" or "CURDEF" or "ACCTID" || NumericTags.Contains(name))
            {
                // The same depth comparison the aggregate branch below makes, so a leaf is refused exactly
                // where a child aggregate in its place would be. Only aggregates were checked, so a leaf
                // inside an aggregate nested at the limit was retained one level past it - the shared
                // nesting ceiling being ineffective at its own boundary for OFX alone, while the camt and
                // Flex readers check every retained element. Whatever the parse retains is checked, not
                // just whatever the loop calls a node.
                if (stack.Count - 1 > maxDepth)
                {
                    bound = OfxParseBound.NestingTooDeep;
                    break;
                }

                // Leaves are charged too. They are not aggregates, so an earlier version of this budget
                // never counted them - and a document of hundreds of thousands of uniquely named leaf
                // tags built an arbitrarily large dictionary and string graph while the aggregate count
                // stayed near zero. Same shape as attributes escaping the camt subtree budget: whatever
                // the parse retains has to be charged, not just whatever the loop calls a node.
                if (++nodes > maxNodes)
                {
                    bound = OfxParseBound.TooManyNodes;
                    break;
                }

                var decoded = DecodeEntities(value);
                var leaves = stack.Peek().Leaves;
                // Conflicting account or currency evidence cannot become authoritative by overwriting its predecessor.
                leaves[name] = name is "ACCTID" or "CURDEF" or "CURSYM" && leaves.TryGetValue(name, out var previous)
                    && !string.Equals(previous.Trim(), decoded.Trim(), StringComparison.OrdinalIgnoreCase)
                        ? string.Empty
                        : decoded;
            }
            else
            {
                if (selfClosing)
                {
                    continue;
                }

                // stack carries the synthetic OFX-ROOT pushed before the walk, so its Count is one more
                // than the aggregate depth the document actually declares. Comparing Count directly
                // refused a document nested at exactly MaxNestingDepth, one level earlier than the camt
                // and Flex guards, which accept reader.Depth == MaxNestingDepth. The same configured
                // limit has to mean the same thing in every connector that reads it.
                if (stack.Count - 1 > maxDepth)
                {
                    bound = OfxParseBound.NestingTooDeep;
                    break;
                }

                if (++nodes > maxNodes)
                {
                    bound = OfxParseBound.TooManyNodes;
                    break;
                }

                var aggregate = new OfxNode(name, stack.Peek());

                // Counted here rather than only in CollectEntries. Entry discovery ran after the whole
                // tree was retained, so a document carrying maxEntries + 1 compact entries stayed under
                // both the byte cap and the node budget and still built every node object, and then every
                // flattened dictionary, before the record bound could fire. IsEntryNode only needs the
                // name and the parent, both of which are known here.
                if (IsEntryNode(aggregate, additionalEntries) && ++entryCount > maxEntries)
                {
                    bound = OfxParseBound.TooManyEntries;
                    break;
                }

                stack.Peek().Children.Add(aggregate);
                stack.Push(aggregate);
            }
        }

        var entries = new List<IReadOnlyDictionary<string, string>>();
        if (bound == OfxParseBound.None && !CollectEntries(root, null, entries, maxEntries, additionalEntries))
        {
            bound = OfxParseBound.TooManyEntries;
        }

        var accounts = entries.Select(entry => entry.GetValueOrDefault("ACCTID")?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var accountId = accounts.Length == 1 && !string.IsNullOrWhiteSpace(accounts[0]) ? accounts[0] : null;
        return new OfxDocument(accountId, entries) { StatementCount = statementCount };
    }

    private static bool IsEntryNode(OfxNode node, IReadOnlySet<string>? additionalEntries)
    {
        if (WrapperAggregates.Contains(node.Name) || additionalEntries?.Contains(node.Name) == true)
        {
            return true;
        }

        // Detail aggregates count as entries only when emitted bare (not inside a wrapper).
        return DetailAggregates.Contains(node.Name)
            && (node.Parent is null || !WrapperAggregates.Contains(node.Parent.Name));
    }

    // Returns false when the entry bound stopped the walk. One entry past the bound is collected so the
    // caller can tell "exactly at the bound" from "over it" by count alone.
    private static bool CollectEntries(
        OfxNode node,
        string? accountId,
        List<IReadOnlyDictionary<string, string>> entries,
        int maxEntries,
        IReadOnlySet<string>? additionalEntries)
    {
        if (node.Name is "STMTRS" or "CCSTMTRS" or "INVSTMTRS")
            accountId = StatementAccount(node);

        if (IsEntryNode(node, additionalEntries))
        {
            var entry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [AggregateColumn] = node.Name.ToUpperInvariant()
            };
            FlattenLeaves(node, entry, additionalEntries);
            // A row may repeat its containing header, but cannot replace missing/ambiguous
            // header authority or authorize itself under a contradictory account.
            if (entry.TryGetValue("ACCTID", out var rowAccount)
                && !string.Equals(rowAccount.Trim(), accountId, StringComparison.OrdinalIgnoreCase))
            {
                entry["ACCTID"] = string.Empty;
            }
            // Currency belongs to the containing statement, never the first statement in the file.
            // A row-level currency remains authoritative, including an explicitly blank value.
            if (!entry.ContainsKey("CURSYM") && !entry.ContainsKey("CURDEF"))
            {
                for (var parent = node.Parent; parent is not null; parent = parent.Parent)
                {
                    if (parent.Name is "STMTRS" or "CCSTMTRS" or "INVSTMTRS")
                    {
                        if (parent.Leaves.TryGetValue("CURDEF", out var currency))
                            entry["CURDEF"] = currency;
                        break;
                    }
                }
            }
            NormalizeEntry(entry, accountId);
            if (additionalEntries is not null)
                entry[StatementAccountColumn] = accountId ?? string.Empty;
            entries.Add(entry);
            if (entries.Count > maxEntries)
            {
                return false;
            }
        }

        // Keep walking children even below an entry aggregate so a malformed SGML file
        // with an unclosed entry (the next entry parses as a nested child) still yields
        // every entry instead of silently merging them.
        foreach (var child in node.Children)
        {
            if (!CollectEntries(child, accountId, entries, maxEntries, additionalEntries))
            {
                return false;
            }
        }

        return true;
    }

    private static void FlattenLeaves(OfxNode node, IDictionary<string, string> entry, IReadOnlySet<string>? additionalEntries)
    {
        foreach (var (tag, value) in node.Leaves)
        {
            entry.TryAdd(tag, value);
        }

        foreach (var child in node.Children)
        {
            // Children that are entries in their own right keep their tags to themselves.
            if (!IsEntryNode(child, additionalEntries))
            {
                FlattenLeaves(child, entry, additionalEntries);
            }
        }
    }

    /// <summary>
    /// Backfills the uniform pseudo-columns so one mapping profile covers every aggregate
    /// shape: TRNTYPE falls back to the aggregate name, DTPOSTED to trade/as-of dates,
    /// TRNAMT to totals/balances/market values, and dates lose their time component.
    /// </summary>
    private static void NormalizeEntry(Dictionary<string, string> entry, string? accountId)
    {
        // Document-wide column mapping claims Currency once. Every row must expose the same
        // exact key even when some rows supply CURSYM and others inherit CURDEF.
        if (!entry.ContainsKey("CURSYM") && entry.TryGetValue("CURDEF", out var currency))
        {
            entry["CURSYM"] = currency;
        }

        foreach (var tag in DateTags)
        {
            if (entry.TryGetValue(tag, out var raw))
            {
                entry[tag] = NormalizeOfxDate(raw);
            }
        }

        if (!entry.ContainsKey("TRNTYPE"))
        {
            entry["TRNTYPE"] = entry[AggregateColumn];
        }

        if (!entry.ContainsKey("DTPOSTED"))
        {
            if (entry.TryGetValue("DTTRADE", out var tradeDate))
            {
                entry["DTPOSTED"] = tradeDate;
            }
            else if (entry.TryGetValue("DTASOF", out var asOfDate))
            {
                entry["DTPOSTED"] = asOfDate;
            }
            else if (entry.TryGetValue("DTPRICEASOF", out var priceAsOfDate))
            {
                entry["DTPOSTED"] = priceAsOfDate;
            }
        }

        if (!entry.ContainsKey("TRNAMT"))
        {
            if (entry.TryGetValue("TOTAL", out var total))
            {
                entry["TRNAMT"] = total;
            }
            else if (entry.TryGetValue("BALAMT", out var balance))
            {
                entry["TRNAMT"] = balance;
            }
            else if (entry.TryGetValue("MKTVAL", out var marketValue))
            {
                entry["TRNAMT"] = marketValue;
            }
        }

        if (!entry.ContainsKey("TICKER") && entry.TryGetValue("UNIQUEID", out var uniqueId))
        {
            entry["TICKER"] = uniqueId;
        }

        if (!entry.ContainsKey("ACCTID") && !string.IsNullOrWhiteSpace(accountId))
        {
            entry["ACCTID"] = accountId;
        }
    }

    /// <summary>OFX timestamps ("20260601120000.000[-5:EST]") reduce to their yyyyMMdd date.</summary>
    private static string NormalizeOfxDate(string value)
    {
        var trimmed = value.Trim();
        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits]))
        {
            digits++;
        }

        return digits >= 8 ? trimmed[..8] : trimmed;
    }

    private static string? StatementAccount(OfxNode statement)
    {
        var identities = new List<string>();
        if (statement.Leaves.TryGetValue("ACCTID", out var directAccount))
            identities.Add(directAccount.Trim());
        foreach (var header in statement.Children)
        {
            if (header.Name is "BANKACCTFROM" or "CCACCTFROM" or "INVACCTFROM")
                identities.Add(header.Leaves.TryGetValue("ACCTID", out var account) ? account.Trim() : string.Empty);
        }
        // Conflicting or blank header identities cannot supply authoritative account evidence.
        var distinct = identities.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return distinct.Length == 1 && distinct[0].Length > 0 ? distinct[0] : null;
    }

    private static string SkipSgmlHeader(string content)
    {
        var start = content.IndexOf('<');
        return start <= 0 ? content : content[start..];
    }

    private static string NormalizeTagName(string rawTag)
    {
        // XML allows spaces, tabs, CR and LF between an element name and its attributes.
        var space = rawTag.IndexOfAny([' ', '\t', '\r', '\n']);
        return (space < 0 ? rawTag : rawTag[..space]).Trim().ToUpperInvariant();
    }

    private static string DecodeEntities(string value)
    {
        if (!value.Contains('&', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value);
        builder.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'");
        return builder.ToString();
    }

    private sealed class OfxNode(string name, OfxNode? parent)
    {
        public string Name { get; } = name;
        public OfxNode? Parent { get; } = parent;
        public Dictionary<string, string> Leaves { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<OfxNode> Children { get; } = [];
    }
}

/// <summary>A parsed OFX file flattened into uniform per-entry tag dictionaries.</summary>
public sealed record OfxDocument(
    string? AccountId,
    IReadOnlyList<IReadOnlyDictionary<string, string>> Entries)
{
    /// <summary>Number of containing statement sections, including empty sections.</summary>
    public int StatementCount { get; init; }
}

/// <summary>Which ingress bound, if any, stopped an OFX parse before the document was complete.</summary>
public enum OfxParseBound
{
    /// <summary>The document was parsed in full.</summary>
    None = 0,

    /// <summary>Entry discovery stopped the parse.</summary>
    TooManyEntries = 1,

    /// <summary>Aggregate nesting exceeded the depth bound.</summary>
    NestingTooDeep = 2,

    /// <summary>The retained node budget - aggregates plus leaves - stopped the parse.</summary>
    TooManyNodes = 3,
}
