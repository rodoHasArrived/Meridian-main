using Meridian.Contracts.SecurityMaster;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// Read-only interest-rate fixings over REST/JSON: the reference rates a publisher sets once per
/// publishing day (an overnight rate, a term rate, a policy rate). The definition states each
/// series' unit and currency, what the row date means and whether the source is the rate's own
/// publisher, because none of these can be read from the numbers.
/// </summary>
/// <remarks>
/// A response must hold every fixing of the requested window. Schema version 1 has no pagination
/// here: a page read as the whole answer would turn unread dates into dates without a fixing.
/// </remarks>
public sealed record DeclarativeRateFixingsCapability
{
    /// <summary>HTTP method. Only <c>GET</c> is supported.</summary>
    public string? Method { get; init; }

    /// <summary>
    /// Path relative to the base URL. Placeholders: <c>{{series}}</c> (the provider's code of the
    /// requested series), <c>{{startDate}}</c> and <c>{{endDate}}</c>.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>Query parameters; values may be literals or placeholders.</summary>
    public Dictionary<string, string>? Query { get; init; }

    /// <summary>Format of <c>{{startDate}}</c> and <c>{{endDate}}</c>. Default <c>yyyy-MM-dd</c>.</summary>
    public string? RequestDateFormat { get; init; }

    /// <summary>Path to the array of rows. Use <c>$</c> for a top-level array.</summary>
    public string? RowsPath { get; init; }

    /// <summary>Row field paths, relative to each row.</summary>
    public DeclarativeRateFixingFieldMap? Fields { get; init; }

    /// <summary>
    /// The series this source publishes, keyed by the name Meridian users ask for (for example
    /// <c>SONIA</c>). Only declared series can be requested.
    /// </summary>
    public Dictionary<string, DeclarativeRateSeries>? Series { get; init; }

    /// <summary>Required meaning of each number.</summary>
    public DeclarativeRateFixingSemantics? Semantics { get; init; }
}

/// <summary>Where a fixing is found in a row. One row is one fixing of one series for one date.</summary>
public sealed record DeclarativeRateFixingFieldMap
{
    /// <summary>The date the rate applies to (required).</summary>
    public string? Date { get; init; }

    /// <summary>The rate (required). An explicit null is a date the publisher did not fix.</summary>
    public string? Value { get; init; }

    /// <summary>
    /// Optional series code of the row. When mapped, every row must carry the code that was
    /// requested: a row for another series is a changed response, not an answer.
    /// </summary>
    public string? Series { get; init; }
}

/// <summary>One published series.</summary>
public sealed record DeclarativeRateSeries
{
    /// <summary>The provider's own code, sent as <c>{{series}}</c>. Defaults to the series name.</summary>
    public string? Code { get; init; }

    /// <summary><c>percent</c>, <c>fraction</c> or <c>basisPoints</c> (required; never inferred from the size of a rate).</summary>
    public string? Unit { get; init; }

    /// <summary>ISO 4217 currency the rate is for (required).</summary>
    public string? Currency { get; init; }

    /// <summary>What the series is, for example <c>Sterling Overnight Index Average</c> (required).</summary>
    public string? Description { get; init; }
}

/// <summary>Declared meaning of the fixings.</summary>
public sealed record DeclarativeRateFixingSemantics
{
    /// <summary>
    /// Must be <c>publishedFixing</c>: a rate the publisher set for the date. Forecasts, quotes,
    /// yields and economic statistics are different observations and are not accepted here.
    /// </summary>
    public string? Observation { get; init; }

    /// <summary>
    /// <c>administrator</c>: this source is the rate's own publisher of record, so an operator may
    /// record its fixings as contractual index fixings. <c>distributor</c>: it redistributes another
    /// publisher's rate; its fixings can be read and compared but not recorded as contractual.
    /// Required; the operator who writes the definition makes this statement.
    /// </summary>
    public string? Authority { get; init; }

    /// <summary>
    /// Must be <c>effectiveDate</c>: each row is dated by the day the rate applies to. A source that
    /// dates rows by the day of publication is refused, because shifting it back needs the
    /// publisher's calendar.
    /// </summary>
    public string? DateMeaning { get; init; }

    /// <summary>
    /// Business days between the date a rate applies to and its publication (0-5), when the
    /// publisher states one. Shown to operators; no date is moved by it.
    /// </summary>
    public int? PublicationLagBusinessDays { get; init; }

    /// <summary>What the publisher fixes and when, for example <c>Published 09:00 London on the next business day</c> (required).</summary>
    public string? Description { get; init; }

    /// <summary>Format of the date field. Default <c>yyyy-MM-dd</c>.</summary>
    public string? DateFormat { get; init; }

    /// <summary>Longest window one request may cover (1-366 days). Default 366.</summary>
    public int? MaxWindowDays { get; init; }
}

/// <summary>Unit of a published rate.</summary>
public enum DeclarativeRateUnit
{
    /// <summary>5.25 means 5.25% a year.</summary>
    Percent,
    /// <summary>0.0525 means 5.25% a year.</summary>
    Fraction,
    /// <summary>525 means 5.25% a year.</summary>
    BasisPoints
}

/// <summary>Whether a source is the publisher of record of the rates it serves.</summary>
public enum DeclarativeRateAuthority
{
    /// <summary>The rate's own publisher of record.</summary>
    Administrator,
    /// <summary>Redistributes another publisher's rate.</summary>
    Distributor
}

/// <summary>One validated series.</summary>
/// <param name="SeriesId">Name Meridian users ask for.</param>
/// <param name="Code">Provider's code, sent in the request.</param>
/// <param name="Unit">Declared unit.</param>
/// <param name="Currency">Declared currency.</param>
/// <param name="Description">What the series is.</param>
public sealed record DeclarativeRateSeriesSpec(string SeriesId, string Code, DeclarativeRateUnit Unit, string Currency, string Description);

/// <summary>Validated interest-rate fixing capability with typed values.</summary>
public sealed record DeclarativeRateFixingsSpec
{
    /// <summary>Path template.</summary>
    public required string PathTemplate { get; init; }
    /// <summary>Query template in declaration order.</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> QueryTemplate { get; init; }
    /// <summary>Request date format.</summary>
    public required string RequestDateFormat { get; init; }
    /// <summary>Rows path.</summary>
    public required DeclarativeJsonPath RowsPath { get; init; }
    /// <summary>Date field.</summary>
    public required DeclarativeJsonPath DateField { get; init; }
    /// <summary>Rate field.</summary>
    public required DeclarativeJsonPath ValueField { get; init; }
    /// <summary>Series-code field, when rows name their series.</summary>
    public DeclarativeJsonPath? SeriesField { get; init; }
    /// <summary>Declared series by name (case-insensitive).</summary>
    public required IReadOnlyDictionary<string, DeclarativeRateSeriesSpec> Series { get; init; }
    /// <summary>Whether the source is the publisher of record.</summary>
    public required DeclarativeRateAuthority Authority { get; init; }
    /// <summary>Declared business days from the applicable date to publication, when stated.</summary>
    public int? PublicationLagBusinessDays { get; init; }
    /// <summary>What the publisher fixes and when.</summary>
    public required string Description { get; init; }
    /// <summary>Date format.</summary>
    public required string DateFormat { get; init; }
    /// <summary>Longest window one request may cover.</summary>
    public required int MaxWindowDays { get; init; }
}

public static partial class DeclarativeConnectorDocument
{
    private const int MaxRateSeries = 100;
    private static readonly string[] RatePlaceholders = ["series", "startDate", "endDate"];

    private static DeclarativeRateFixingsSpec? ValidateRateFixings(DeclarativeRateFixingsCapability fixings, List<DeclarativeConnectorDiagnostic> d)
    {
        void Add(string path, string code, string message) => d.Add(new(path, code, message));
        const string p = "rateFixings";
        var before = d.Count;

        if (!string.Equals(fixings.Method ?? "GET", "GET", StringComparison.OrdinalIgnoreCase))
            Add($"{p}.method", "unsupported-value", "Only GET is supported: a read capability must not change provider state.");
        ValidateRequestPath(fixings.Path, $"{p}.path", d, RatePlaceholders);
        foreach (var (key, value) in fixings.Query ?? new())
        {
            if (!TokenName().IsMatch(key))
                Add($"{p}.query.{key}", "invalid-name", "Query parameter names may contain letters, digits, '.', '_' and '-'.");
            ValidatePlaceholders(value ?? string.Empty, $"{p}.query.{key}", d, RatePlaceholders);
        }

        var templates = string.Join('\n', (fixings.Query ?? new()).Values.Append(fixings.Path));
        bool Uses(string placeholder) => templates.Contains("{{" + placeholder + "}}", StringComparison.Ordinal);
        // Without both dates the provider chooses the window, and a missing date would not mean "no fixing".
        if (!Uses("startDate") || !Uses("endDate"))
            Add($"{p}.path", "unbounded-request", "The request must send {{startDate}} and {{endDate}}, so a date without a row is a date without a fixing.");
        if (fixings.RequestDateFormat is { } requestFormat && !IsSafeDateFormat(requestFormat))
            Add($"{p}.requestDateFormat", "invalid-format", "requestDateFormat must be a date-only format such as yyyy-MM-dd or yyyyMMdd.");

        var series = new Dictionary<string, DeclarativeRateSeriesSpec>(StringComparer.OrdinalIgnoreCase);
        if (fixings.Series is not { Count: > 0 })
            Add($"{p}.series", "required", "Declare at least one series with its unit and currency.");
        else if (fixings.Series.Count > MaxRateSeries)
            Add($"{p}.series", "out-of-range", $"At most {MaxRateSeries} series can be declared.");
        foreach (var (name, declared) in fixings.Series ?? new())
        {
            var at = $"{p}.series.{name}";
            if (!TokenName().IsMatch(name) || name.Length > 48 || !char.IsAsciiLetterOrDigit(name[0]) || name.Contains("..", StringComparison.Ordinal))
            {
                Add(at, "invalid-name", "A series name starts with a letter or digit and may contain letters, digits, '.', '_' and '-' (at most 48 characters, no '..').");
                continue;
            }

            var code = declared?.Code ?? name;
            // The code becomes a path or query value. A dot segment would address another endpoint of the same host.
            if (string.IsNullOrWhiteSpace(code) || code.Length > 96 || code != code.Trim() || code.Trim('.').Length == 0
                || code.Contains("..", StringComparison.Ordinal) || code.Any(static c => char.IsControl(c) || c is '/' or '\\' or '?' or '#' or '%'))
                Add($"{at}.code", "invalid-name", "code must be the provider's series code (at most 96 characters, without '/', '\\', '?', '#', '%', '..' or surrounding spaces).");
            if (!TryParseEnum<DeclarativeRateUnit>(declared?.Unit, out var unit))
                Add($"{at}.unit", "undeclared-unit",
                    "unit must be percent (5.25), fraction (0.0525) or basisPoints (525). Meridian does not infer a unit from the size of a rate.");
            string? currency = null;
            if (declared?.Currency is null || !CurrencyPattern().IsMatch(declared.Currency))
                Add($"{at}.currency", "required", "currency must be a three-letter ISO 4217 code.");
            else if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(declared.Currency, out currency, out var refusal))
                Add($"{at}.currency", "unsupported-minor-unit", refusal!);
            if (string.IsNullOrWhiteSpace(declared?.Description) || declared.Description.Length > 160 || declared.Description.Any(char.IsControl))
                Add($"{at}.description", "required", "description must say what the series is (at most 160 characters).");
            if (d.Count == before && !series.TryAdd(name, new(name, code, unit, currency!, declared!.Description!.Trim())))
                Add(at, "duplicate-series", $"{name} is declared more than once (series names ignore case).");
        }

        // One series needs no placeholder; several answered by one address could not be told apart.
        if (!Uses("series") && fixings.Series is { Count: > 1 })
            Add($"{p}.path", "ambiguous-request", "A definition with several series must send {{series}}, so each request asks for one of them.");

        var semantics = fixings.Semantics;
        var authority = DeclarativeRateAuthority.Distributor;
        if (semantics is null)
        {
            Add($"{p}.semantics", "required", "semantics is required: Meridian does not infer what a published rate means.");
        }
        else
        {
            if (!string.Equals(semantics.Observation, "publishedFixing", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.semantics.observation", "unsupported-value",
                    "observation must be publishedFixing. Forecasts, quotes, yields and economic statistics are not fixings.");
            if (!TryParseEnum(semantics.Authority, out authority))
                Add($"{p}.semantics.authority", "undeclared-authority",
                    "authority must be administrator (this source is the rate's publisher of record) or distributor (it redistributes another publisher's rate).");
            if (!string.Equals(semantics.DateMeaning, "effectiveDate", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.semantics.dateMeaning", "unsupported-value",
                    "dateMeaning must be effectiveDate: each row is dated by the day the rate applies to. A source dated by publication day is not supported.");
            if (semantics.PublicationLagBusinessDays is < 0 or > 5)
                Add($"{p}.semantics.publicationLagBusinessDays", "out-of-range", "publicationLagBusinessDays must be between 0 and 5.");
            if (string.IsNullOrWhiteSpace(semantics.Description) || semantics.Description.Length > 160 || semantics.Description.Any(char.IsControl))
                Add($"{p}.semantics.description", "required", "description must say what the publisher fixes and when (at most 160 characters).");
            if (semantics.DateFormat is { } format && !IsSafeDateFormat(format))
                Add($"{p}.semantics.dateFormat", "invalid-format", "dateFormat must be a date-only format such as yyyy-MM-dd.");
            if (semantics.MaxWindowDays is < 1 or > 366)
                Add($"{p}.semantics.maxWindowDays", "out-of-range", "maxWindowDays must be between 1 and 366.");
        }

        var rows = ParsePath(fixings.RowsPath, $"{p}.rowsPath", d);
        var f = fixings.Fields;
        if (f is null)
            Add($"{p}.fields", "required", "fields is required.");
        var date = ParsePath(f?.Date, $"{p}.fields.date", d);
        var rateField = ParsePath(f?.Value, $"{p}.fields.value", d);
        var seriesField = f?.Series is null ? null : ParsePath(f.Series, $"{p}.fields.series", d);

        return d.Count > before
            ? null
            : new DeclarativeRateFixingsSpec
            {
                PathTemplate = fixings.Path!,
                QueryTemplate = (fixings.Query ?? new()).ToList(),
                RequestDateFormat = fixings.RequestDateFormat ?? "yyyy-MM-dd",
                RowsPath = rows!,
                DateField = date!,
                ValueField = rateField!,
                SeriesField = seriesField,
                Series = series,
                Authority = authority,
                PublicationLagBusinessDays = semantics!.PublicationLagBusinessDays,
                Description = semantics.Description!.Trim(),
                DateFormat = semantics.DateFormat ?? "yyyy-MM-dd",
                MaxWindowDays = semantics.MaxWindowDays ?? 366
            };
    }
}
