namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// Read-only reference exchange-rate fixings over REST/JSON: the rates a publisher sets once per
/// publishing day against one base currency. The definition states which side of each number is the
/// base currency, because publishers disagree (the ECB publishes dollars per euro, most other
/// central banks publish home currency per foreign unit) and the numbers alone do not say.
/// </summary>
/// <remarks>
/// A response must hold every fixing of the requested window. Schema version 1 has no pagination
/// here: a page read as the whole answer would turn unread dates into dates without a fixing.
/// </remarks>
public sealed record DeclarativeFxFixingsCapability
{
    /// <summary>HTTP method. Only <c>GET</c> is supported.</summary>
    public string? Method { get; init; }

    /// <summary>
    /// Path relative to the base URL. Placeholders: <c>{{startDate}}</c>, <c>{{endDate}}</c>, and
    /// either <c>{{currency}}</c> (one request per currency) or <c>{{currencies}}</c> (one request,
    /// comma-separated codes).
    /// </summary>
    public string? Path { get; init; }

    /// <summary>Query parameters; values may be literals or placeholders.</summary>
    public Dictionary<string, string>? Query { get; init; }

    /// <summary>Format of <c>{{startDate}}</c> and <c>{{endDate}}</c>. Default <c>yyyy-MM-dd</c>.</summary>
    public string? RequestDateFormat { get; init; }

    /// <summary>Path to the array of rows. Use <c>$</c> for a top-level array.</summary>
    public string? RowsPath { get; init; }

    /// <summary>Row field paths, relative to each row.</summary>
    public DeclarativeFxFixingFieldMap? Fields { get; init; }

    /// <summary>Required meaning of each number.</summary>
    public DeclarativeFxFixingSemantics? Semantics { get; init; }
}

/// <summary>
/// Where fixings are found in a row. A row holds either one fixing (<see cref="Rate"/>) or one
/// column per currency (<see cref="Rates"/>), never both.
/// </summary>
public sealed record DeclarativeFxFixingFieldMap
{
    /// <summary>Fixing date (required).</summary>
    public string? Date { get; init; }

    /// <summary>The rate, when each row is one fixing.</summary>
    public string? Rate { get; init; }

    /// <summary>
    /// The currency a one-fixing row is for. Required unless the request asks for one currency at a
    /// time with <c>{{currency}}</c>.
    /// </summary>
    public string? Currency { get; init; }

    /// <summary>
    /// How many units of the currency the rate is quoted for (1, 10, 100, ...), for publishers that
    /// quote small currencies per hundred. Only with quotation <c>basePerCurrency</c>.
    /// </summary>
    public string? Units { get; init; }

    /// <summary>Optional base-currency field. When mapped, every row must name the declared base currency.</summary>
    public string? BaseCurrency { get; init; }

    /// <summary>One rate path per currency, when each row is one date with a column per currency.</summary>
    public Dictionary<string, string>? Rates { get; init; }
}

/// <summary>Declared meaning of the fixings.</summary>
public sealed record DeclarativeFxFixingSemantics
{
    /// <summary>ISO 4217 currency every fixing is quoted against (required).</summary>
    public string? BaseCurrency { get; init; }

    /// <summary>
    /// <c>currencyPerBase</c>: the number is units of the listed currency for one base unit.
    /// <c>basePerCurrency</c>: the number is units of the base currency for the listed currency.
    /// Required; never inferred from the magnitude of a rate.
    /// </summary>
    public string? Quotation { get; init; }

    /// <summary>
    /// Must be <c>publishedFixing</c>: a rate the publisher set for the date. Quotes, bid or ask
    /// prices and indicative rates are different observations and are not accepted here.
    /// </summary>
    public string? Observation { get; init; }

    /// <summary>What the publisher fixes and when, for example <c>Midday fixing, 12:00 local time</c> (required).</summary>
    public string? Description { get; init; }

    /// <summary>Format of the date field. Default <c>yyyy-MM-dd</c>.</summary>
    public string? DateFormat { get; init; }

    /// <summary>Longest window one request may cover (11-366 days). Default 366.</summary>
    public int? MaxWindowDays { get; init; }
}

/// <summary>Which currency a published fixing counts.</summary>
public enum DeclarativeFxQuotation
{
    /// <summary>Units of the listed currency for one unit of the base currency.</summary>
    CurrencyPerBase,
    /// <summary>Units of the base currency for the quoted units of the listed currency.</summary>
    BasePerCurrency
}

/// <summary>Validated exchange-rate fixing capability with typed values.</summary>
public sealed record DeclarativeFxFixingsSpec
{
    /// <summary>Path template.</summary>
    public required string PathTemplate { get; init; }
    /// <summary>Query template in declaration order.</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> QueryTemplate { get; init; }
    /// <summary>Request date format.</summary>
    public required string RequestDateFormat { get; init; }
    /// <summary>One request per currency (<c>{{currency}}</c>).</summary>
    public required bool RequestsEachCurrency { get; init; }
    /// <summary>The request names the currencies, so a row for another one is not an answer to it.</summary>
    public required bool RequestNamesCurrencies { get; init; }
    /// <summary>Rows path.</summary>
    public required DeclarativeJsonPath RowsPath { get; init; }
    /// <summary>Fixing-date field.</summary>
    public required DeclarativeJsonPath DateField { get; init; }
    /// <summary>Rate field of a one-fixing row; null when rows have a column per currency.</summary>
    public DeclarativeJsonPath? RateField { get; init; }
    /// <summary>Currency field of a one-fixing row.</summary>
    public DeclarativeJsonPath? CurrencyField { get; init; }
    /// <summary>Quoted-units field of a one-fixing row.</summary>
    public DeclarativeJsonPath? UnitsField { get; init; }
    /// <summary>Base-currency field.</summary>
    public DeclarativeJsonPath? BaseCurrencyField { get; init; }
    /// <summary>Rate path per currency; empty when each row is one fixing.</summary>
    public required IReadOnlyDictionary<string, DeclarativeJsonPath> RateColumns { get; init; }
    /// <summary>Base currency.</summary>
    public required string BaseCurrency { get; init; }
    /// <summary>Quotation direction.</summary>
    public required DeclarativeFxQuotation Quotation { get; init; }
    /// <summary>What the publisher fixes and when.</summary>
    public required string Description { get; init; }
    /// <summary>Date format.</summary>
    public required string DateFormat { get; init; }
    /// <summary>Longest window one request may cover.</summary>
    public required int MaxWindowDays { get; init; }
}

public static partial class DeclarativeConnectorDocument
{
    private const int MaxFxColumns = 200;
    private const int MinFxWindowDays = 11;
    private static readonly string[] FxPlaceholders = ["currency", "currencies", "startDate", "endDate"];

    private static DeclarativeFxFixingsSpec? ValidateFxFixings(DeclarativeFxFixingsCapability fixings, List<DeclarativeConnectorDiagnostic> d)
    {
        void Add(string path, string code, string message) => d.Add(new(path, code, message));
        const string p = "fxFixings";
        var before = d.Count;

        if (!string.Equals(fixings.Method ?? "GET", "GET", StringComparison.OrdinalIgnoreCase))
            Add($"{p}.method", "unsupported-value", "Only GET is supported: a read capability must not change provider state.");
        ValidateRequestPath(fixings.Path, $"{p}.path", d, FxPlaceholders);
        foreach (var (key, value) in fixings.Query ?? new())
        {
            if (!TokenName().IsMatch(key))
                Add($"{p}.query.{key}", "invalid-name", "Query parameter names may contain letters, digits, '.', '_' and '-'.");
            ValidatePlaceholders(value ?? string.Empty, $"{p}.query.{key}", d, FxPlaceholders);
        }

        var templates = string.Join('\n', (fixings.Query ?? new()).Values.Append(fixings.Path));
        bool Uses(string placeholder) => templates.Contains("{{" + placeholder + "}}", StringComparison.Ordinal);
        var each = Uses("currency");
        if (each && Uses("currencies"))
            Add($"{p}.path", "ambiguous-placeholder", "Use {{currency}} (one request per currency) or {{currencies}} (one request), not both.");
        // Without both dates the provider chooses the window, and a missing date would not mean "no fixing".
        if (!Uses("startDate") || !Uses("endDate"))
            Add($"{p}.path", "unbounded-request", "The request must send {{startDate}} and {{endDate}}, so a date without a row is a date without a fixing.");
        if (fixings.RequestDateFormat is { } requestFormat && !IsSafeDateFormat(requestFormat))
            Add($"{p}.requestDateFormat", "invalid-format", "requestDateFormat must be a date-only format such as yyyy-MM-dd or yyyyMMdd.");

        var semantics = fixings.Semantics;
        var quotation = DeclarativeFxQuotation.CurrencyPerBase;
        if (semantics is null)
        {
            Add($"{p}.semantics", "required", "semantics is required: Meridian does not infer which way round an exchange rate is quoted.");
        }
        else
        {
            if (semantics.BaseCurrency is null || !CurrencyPattern().IsMatch(semantics.BaseCurrency))
                Add($"{p}.semantics.baseCurrency", "required", "baseCurrency must be a three-letter ISO 4217 code.");
            if (!TryParseEnum(semantics.Quotation, out quotation))
                Add($"{p}.semantics.quotation", "undeclared-quotation",
                    "quotation must be currencyPerBase (units of the listed currency for one base unit) or basePerCurrency (base currency for the listed currency).");
            if (!string.Equals(semantics.Observation, "publishedFixing", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.semantics.observation", "unsupported-value",
                    "observation must be publishedFixing. Quotes, bid or ask prices and indicative rates are not fixings.");
            if (string.IsNullOrWhiteSpace(semantics.Description) || semantics.Description.Length > 160 || semantics.Description.Any(char.IsControl))
                Add($"{p}.semantics.description", "required", "description must say what the publisher fixes and when (at most 160 characters).");
            if (semantics.DateFormat is { } format && !IsSafeDateFormat(format))
                Add($"{p}.semantics.dateFormat", "invalid-format", "dateFormat must be a date-only format such as yyyy-MM-dd.");
            if (semantics.MaxWindowDays is < MinFxWindowDays or > 366)
                Add($"{p}.semantics.maxWindowDays", "out-of-range",
                    $"maxWindowDays must be between {MinFxWindowDays} (a rate date and its look-back) and 366.");
        }

        var baseCurrency = semantics?.BaseCurrency is { } statedBase && CurrencyPattern().IsMatch(statedBase)
            ? ReadCurrency(statedBase, $"{p}.semantics.baseCurrency", d)
            : null;
        var rows = ParsePath(fixings.RowsPath, $"{p}.rowsPath", d);
        var f = fixings.Fields;
        if (f is null)
            Add($"{p}.fields", "required", "fields is required.");
        var date = ParsePath(f?.Date, $"{p}.fields.date", d);
        DeclarativeJsonPath? Optional(string? text, string name) => text is null ? null : ParsePath(text, $"{p}.fields.{name}", d);
        var rate = Optional(f?.Rate, "rate");
        var currency = Optional(f?.Currency, "currency");
        var units = Optional(f?.Units, "units");
        var baseField = Optional(f?.BaseCurrency, "baseCurrency");
        var columns = new Dictionary<string, DeclarativeJsonPath>(StringComparer.Ordinal);
        foreach (var (code, text) in f?.Rates ?? new())
        {
            var isCode = CurrencyPattern().IsMatch(code);
            var normalized = isCode ? ReadCurrency(code, $"{p}.fields.rates.{code}", d) : null;
            if (isCode && normalized is null)
                continue;
            if (normalized is null || normalized == baseCurrency)
                Add($"{p}.fields.rates.{code}", "invalid-currency", "Each rates entry names an ISO 4217 currency other than the base currency.");
            else if (ParsePath(text, $"{p}.fields.rates.{code}", d) is { } column && !columns.TryAdd(normalized, column))
                Add($"{p}.fields.rates.{code}", "duplicate-currency", $"{normalized} is mapped more than once.");
        }

        if (f is not null)
        {
            var hasColumns = f.Rates is { Count: > 0 };
            if (hasColumns == (f.Rate is not null))
                Add($"{p}.fields", "ambiguous-layout", "Map rate (one fixing per row) or rates (one column per currency), and only one of them.");
            if (f.Rates is { Count: > MaxFxColumns })
                Add($"{p}.fields.rates", "out-of-range", $"At most {MaxFxColumns} currencies can be mapped.");
            if (hasColumns && (f.Currency is not null || f.Units is not null))
                Add($"{p}.fields", "not-applicable", "currency and units describe one-fixing rows and are not used with rates.");
            if (hasColumns && each)
                Add($"{p}.fields.rates", "not-applicable", "A definition that requests each currency separately maps rate, not rates.");
            if (f.Rate is not null && f.Currency is null && !each)
                Add($"{p}.fields.currency", "required", "Map the currency of each row, or request one currency at a time with {{currency}}.");
            if (f.Units is not null && quotation != DeclarativeFxQuotation.BasePerCurrency)
                Add($"{p}.fields.units", "not-applicable", "units counts the listed currency, so it needs quotation basePerCurrency.");
        }

        return d.Count > before
            ? null
            : new DeclarativeFxFixingsSpec
            {
                PathTemplate = fixings.Path!,
                QueryTemplate = (fixings.Query ?? new()).ToList(),
                RequestDateFormat = fixings.RequestDateFormat ?? "yyyy-MM-dd",
                RequestsEachCurrency = each,
                RequestNamesCurrencies = each || Uses("currencies"),
                RowsPath = rows!,
                DateField = date!,
                RateField = rate,
                CurrencyField = currency,
                UnitsField = units,
                BaseCurrencyField = baseField,
                RateColumns = columns,
                BaseCurrency = baseCurrency!,
                Quotation = quotation,
                Description = semantics!.Description!.Trim(),
                DateFormat = semantics.DateFormat ?? "yyyy-MM-dd",
                MaxWindowDays = semantics.MaxWindowDays ?? 366
            };
    }
}
