using System.Globalization;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// Read-only corporate-action capability over REST/JSON: cash dividends and share splits
/// (including reverse splits). Each row describes one provider event; the definition declares
/// which provider type codes mean which Meridian family, so nothing is inferred from field names.
/// </summary>
public sealed record DeclarativeCorporateActionsCapability
{
    /// <summary>HTTP method. Only <c>GET</c> is supported.</summary>
    public string? Method { get; init; }

    /// <summary>
    /// Path relative to the base URL. Placeholders: <c>{{symbol}}</c>, <c>{{startDate}}</c>,
    /// <c>{{endDate}}</c>. The requested range is <see cref="DeclarativeCorporateActionSemantics.HistoryStart"/> to today.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>Query parameters; values may be literals or placeholders.</summary>
    public Dictionary<string, string>? Query { get; init; }

    /// <summary>Format of <c>{{startDate}}</c> and <c>{{endDate}}</c>. Default <c>yyyy-MM-dd</c>.</summary>
    public string? RequestDateFormat { get; init; }

    /// <summary>Path to the array of event rows. Use <c>$</c> for a top-level array.</summary>
    public string? RowsPath { get; init; }

    /// <summary>Row field paths, relative to each row.</summary>
    public DeclarativeCorporateActionFieldMap? Fields { get; init; }

    /// <summary>Provider type codes for each supported family. At least one family is required.</summary>
    public DeclarativeCorporateActionTypeMap? Types { get; init; }

    /// <summary>Optional cursor pagination, with the same rules as historical bars.</summary>
    public DeclarativePagination? Pagination { get; init; }

    /// <summary>Required meaning of dates, amounts and ratios.</summary>
    public DeclarativeCorporateActionSemantics? Semantics { get; init; }
}

/// <summary>Where each corporate-action value is found in a row.</summary>
public sealed record DeclarativeCorporateActionFieldMap
{
    /// <summary>Provider event type code (required).</summary>
    public string? Type { get; init; }

    /// <summary>Ex-date (required).</summary>
    public string? ExDate { get; init; }

    /// <summary>Optional record date.</summary>
    public string? RecordDate { get; init; }

    /// <summary>Optional payable date.</summary>
    public string? PayableDate { get; init; }

    /// <summary>Cash amount per share; required when cash dividends are mapped.</summary>
    public string? CashAmount { get; init; }

    /// <summary>Optional per-row currency of the cash amount; otherwise the declared currency applies.</summary>
    public string? Currency { get; init; }

    /// <summary>New shares per old share (2 for a 2-for-1 split). Use this or <see cref="SplitNewShares"/> with <see cref="SplitOldShares"/>.</summary>
    public string? SplitFactor { get; init; }

    /// <summary>New-share side of a ratio (4 in 4-for-1).</summary>
    public string? SplitNewShares { get; init; }

    /// <summary>Old-share side of a ratio (1 in 4-for-1).</summary>
    public string? SplitOldShares { get; init; }

    /// <summary>Optional native event identifier, retained as the observation's provider identity.</summary>
    public string? EventId { get; init; }

    /// <summary>Optional native event version or amendment number.</summary>
    public string? EventVersion { get; init; }

    /// <summary>Optional instrument field. When mapped, rows for another instrument are refused.</summary>
    public string? Symbol { get; init; }
}

/// <summary>Provider type codes per family. Codes are compared case-insensitively.</summary>
public sealed record DeclarativeCorporateActionTypeMap
{
    /// <summary>Codes meaning a cash dividend.</summary>
    public string[]? CashDividend { get; init; }

    /// <summary>Codes meaning a share split or reverse split; the ratio decides which.</summary>
    public string[]? Split { get; init; }
}

/// <summary>Declared meaning of a corporate-action row.</summary>
public sealed record DeclarativeCorporateActionSemantics
{
    /// <summary>Format of every date field. Default <c>yyyy-MM-dd</c>.</summary>
    public string? DateFormat { get; init; }

    /// <summary>
    /// ISO 4217 currency of cash amounts when no currency field is mapped. Required for cash
    /// dividends without a currency field: an amount of unknown currency is never admitted.
    /// </summary>
    public string? Currency { get; init; }

    /// <summary>
    /// First ex-date (<c>yyyy-MM-dd</c>) the provider is asked for and the start of the coverage
    /// Meridian records. Required so a completed fetch states exactly which period it covers.
    /// </summary>
    public string? HistoryStart { get; init; }
}

/// <summary>Validated corporate-action capability with typed values.</summary>
public sealed record DeclarativeCorporateActionsSpec
{
    /// <summary>Path template.</summary>
    public required string PathTemplate { get; init; }
    /// <summary>Query template in declaration order.</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> QueryTemplate { get; init; }
    /// <summary>Request date format.</summary>
    public required string RequestDateFormat { get; init; }
    /// <summary>Rows path.</summary>
    public required DeclarativeJsonPath RowsPath { get; init; }
    /// <summary>Type field.</summary>
    public required DeclarativeJsonPath TypeField { get; init; }
    /// <summary>Ex-date field.</summary>
    public required DeclarativeJsonPath ExDateField { get; init; }
    /// <summary>Record-date field.</summary>
    public DeclarativeJsonPath? RecordDateField { get; init; }
    /// <summary>Payable-date field.</summary>
    public DeclarativeJsonPath? PayableDateField { get; init; }
    /// <summary>Cash amount field.</summary>
    public DeclarativeJsonPath? CashAmountField { get; init; }
    /// <summary>Currency field.</summary>
    public DeclarativeJsonPath? CurrencyField { get; init; }
    /// <summary>Split factor field.</summary>
    public DeclarativeJsonPath? SplitFactorField { get; init; }
    /// <summary>Split new-shares field.</summary>
    public DeclarativeJsonPath? SplitNewSharesField { get; init; }
    /// <summary>Split old-shares field.</summary>
    public DeclarativeJsonPath? SplitOldSharesField { get; init; }
    /// <summary>Event identifier field.</summary>
    public DeclarativeJsonPath? EventIdField { get; init; }
    /// <summary>Event version field.</summary>
    public DeclarativeJsonPath? EventVersionField { get; init; }
    /// <summary>Instrument field.</summary>
    public DeclarativeJsonPath? SymbolField { get; init; }
    /// <summary>Codes meaning a cash dividend (upper-cased).</summary>
    public required IReadOnlySet<string> CashDividendCodes { get; init; }
    /// <summary>Codes meaning a split (upper-cased).</summary>
    public required IReadOnlySet<string> SplitCodes { get; init; }
    /// <summary>Optional cursor path.</summary>
    public DeclarativeJsonPath? CursorPath { get; init; }
    /// <summary>Cursor query parameter.</summary>
    public string? CursorParameter { get; init; }
    /// <summary>Maximum pages per fetch.</summary>
    public required int MaxPages { get; init; }
    /// <summary>Date format of every date field.</summary>
    public required string DateFormat { get; init; }
    /// <summary>Declared currency of cash amounts when no currency field is mapped.</summary>
    public string? Currency { get; init; }
    /// <summary>First ex-date requested and covered.</summary>
    public required DateOnly HistoryStart { get; init; }
}

public static partial class DeclarativeConnectorDocument
{
    private static DeclarativeCorporateActionsSpec? ValidateCorporateActions(
        DeclarativeCorporateActionsCapability actions,
        List<DeclarativeConnectorDiagnostic> d)
    {
        void Add(string path, string code, string message) => d.Add(new(path, code, message));
        const string p = "corporateActions";
        var before = d.Count;

        if (!string.Equals(actions.Method ?? "GET", "GET", StringComparison.OrdinalIgnoreCase))
            Add($"{p}.method", "unsupported-value", "Only GET is supported: a read capability must not change provider state.");

        ValidateRequestPath(actions.Path, $"{p}.path", d);
        foreach (var (key, value) in actions.Query ?? new())
        {
            if (!TokenName().IsMatch(key))
                Add($"{p}.query.{key}", "invalid-name", "Query parameter names may contain letters, digits, '.', '_' and '-'.");
            ValidatePlaceholders(value ?? string.Empty, $"{p}.query.{key}", d);
        }

        if (actions.RequestDateFormat is { } requestFormat && !IsSafeDateFormat(requestFormat))
            Add($"{p}.requestDateFormat", "invalid-format", "requestDateFormat must be a date-only format such as yyyy-MM-dd or yyyyMMdd.");

        var rows = ParsePath(actions.RowsPath, $"{p}.rowsPath", d);
        var f = actions.Fields;
        if (f is null)
            Add($"{p}.fields", "required", "fields is required.");
        var type = ParsePath(f?.Type, $"{p}.fields.type", d);
        var exDate = ParsePath(f?.ExDate, $"{p}.fields.exDate", d);
        DeclarativeJsonPath? Optional(string? text, string name) => text is null ? null : ParsePath(text, $"{p}.fields.{name}", d);
        var recordDate = Optional(f?.RecordDate, "recordDate");
        var payableDate = Optional(f?.PayableDate, "payableDate");
        var cashAmount = Optional(f?.CashAmount, "cashAmount");
        var currencyField = Optional(f?.Currency, "currency");
        var splitFactor = Optional(f?.SplitFactor, "splitFactor");
        var splitNew = Optional(f?.SplitNewShares, "splitNewShares");
        var splitOld = Optional(f?.SplitOldShares, "splitOldShares");
        var eventId = Optional(f?.EventId, "eventId");
        var eventVersion = Optional(f?.EventVersion, "eventVersion");
        var symbol = Optional(f?.Symbol, "symbol");

        var cashCodes = NormalizeCodes(actions.Types?.CashDividend, $"{p}.types.cashDividend", d);
        var splitCodes = NormalizeCodes(actions.Types?.Split, $"{p}.types.split", d);
        if (cashCodes.Count == 0 && splitCodes.Count == 0)
            Add($"{p}.types", "required", "types must map provider codes to at least one family (cashDividend or split).");
        foreach (var code in cashCodes.Intersect(splitCodes))
            Add($"{p}.types", "ambiguous-type-code", $"Type code '{code}' is mapped to more than one family.");

        var semantics = actions.Semantics;
        if (semantics is null)
            Add($"{p}.semantics", "required", "semantics is required: Meridian does not infer the meaning of corporate-action fields.");

        if (cashCodes.Count > 0)
        {
            if (cashAmount is null && f?.CashAmount is null)
                Add($"{p}.fields.cashAmount", "required", "cashAmount is required when cash dividends are mapped.");
            if (f?.Currency is null &&
                (string.IsNullOrWhiteSpace(semantics?.Currency) || !CurrencyPattern().IsMatch(semantics.Currency)))
                Add($"{p}.semantics.currency", "required",
                    "currency (ISO 4217) is required when cash dividends are mapped without a currency field. Amounts of unknown currency are not admitted.");
        }

        string? declaredCurrency = null;
        if (semantics?.Currency is { } declared)
        {
            if (!CurrencyPattern().IsMatch(declared))
                Add($"{p}.semantics.currency", "invalid-currency", "currency must be a three-letter ISO 4217 code.");
            else
                declaredCurrency = ReadCurrency(declared, $"{p}.semantics.currency", d);
        }

        if (splitCodes.Count > 0)
        {
            var hasFactor = f?.SplitFactor is not null;
            var hasRatio = f?.SplitNewShares is not null || f?.SplitOldShares is not null;
            if (hasFactor == hasRatio)
                Add($"{p}.fields.splitFactor", "ambiguous-split-ratio",
                    "Map exactly one split representation: splitFactor (new shares per old share), or both splitNewShares and splitOldShares.");
            else if (hasRatio && (f!.SplitNewShares is null || f.SplitOldShares is null))
                Add($"{p}.fields.splitOldShares", "required", "splitNewShares and splitOldShares must both be mapped.");
        }

        if (semantics?.DateFormat is { } dateFormat && !IsSafeDateFormat(dateFormat))
            Add($"{p}.semantics.dateFormat", "invalid-format", "dateFormat must be a date-only format such as yyyy-MM-dd.");

        DateOnly historyStart = default;
        if (semantics is not null &&
            (string.IsNullOrWhiteSpace(semantics.HistoryStart) ||
             !DateOnly.TryParseExact(semantics.HistoryStart.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out historyStart)))
            Add($"{p}.semantics.historyStart", "required",
                "historyStart (yyyy-MM-dd) is required: it is the first ex-date requested and the start of the recorded coverage.");

        DeclarativeJsonPath? cursor = null;
        if (actions.Pagination is { } page)
        {
            if (!string.Equals(page.Type, "cursor", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.pagination.type", "unsupported-value", "Only cursor pagination is supported. The cursor is sent as a query parameter; next-page URLs are never followed.");
            cursor = ParsePath(page.CursorPath, $"{p}.pagination.cursorPath", d);
            if (string.IsNullOrWhiteSpace(page.CursorParameter) || !TokenName().IsMatch(page.CursorParameter))
                Add($"{p}.pagination.cursorParameter", "invalid-name", "cursorParameter must be a query-parameter name.");
            if (page.MaxPages is < 1 or > 1000)
                Add($"{p}.pagination.maxPages", "out-of-range", "maxPages must be between 1 and 1000.");
        }

        if (d.Count > before || rows is null || type is null || exDate is null)
            return null;

        return new DeclarativeCorporateActionsSpec
        {
            PathTemplate = actions.Path!,
            QueryTemplate = (actions.Query ?? new()).ToList(),
            RequestDateFormat = actions.RequestDateFormat ?? "yyyy-MM-dd",
            RowsPath = rows,
            TypeField = type,
            ExDateField = exDate,
            RecordDateField = recordDate,
            PayableDateField = payableDate,
            CashAmountField = cashAmount,
            CurrencyField = currencyField,
            SplitFactorField = splitFactor,
            SplitNewSharesField = splitNew,
            SplitOldSharesField = splitOld,
            EventIdField = eventId,
            EventVersionField = eventVersion,
            SymbolField = symbol,
            CashDividendCodes = cashCodes,
            SplitCodes = splitCodes,
            CursorPath = cursor,
            CursorParameter = actions.Pagination?.CursorParameter,
            MaxPages = actions.Pagination?.MaxPages ?? (cursor is null ? 1 : 20),
            DateFormat = semantics!.DateFormat ?? "yyyy-MM-dd",
            Currency = declaredCurrency,
            HistoryStart = historyStart
        };
    }

    private static HashSet<string> NormalizeCodes(string[]? codes, string path, List<DeclarativeConnectorDiagnostic> d)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (codes is null)
            return result;
        for (var i = 0; i < codes.Length; i++)
        {
            var code = codes[i]?.Trim();
            if (string.IsNullOrEmpty(code) || code.Length > 64 || code.Any(char.IsControl))
            {
                d.Add(new($"{path}[{i}]", "invalid-type-code", "Type codes must be 1-64 printable characters."));
                continue;
            }

            result.Add(code.ToUpperInvariant());
        }

        if (codes.Length == 0)
            d.Add(new(path, "required", "A mapped family needs at least one provider type code."));
        return result;
    }
}
