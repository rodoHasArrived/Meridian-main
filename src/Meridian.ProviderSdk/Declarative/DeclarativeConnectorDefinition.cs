using System.Text.Json.Serialization;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// A shareable, credential-free description of an external financial API that Meridian can call
/// without a dedicated C# adapter. Schema version 1 describes read-only capabilities over REST:
/// daily historical bars, corporate actions and reference exchange-rate fixings. A definition
/// declares only the ones its provider has.
/// </summary>
/// <remarks>
/// <para>
/// The definition is data, not code. It cannot carry credentials (only a
/// <see cref="DeclarativeAuthentication.SecretReference"/> name), executable transforms, static
/// headers or absolute follow-on URLs. Unknown properties are rejected when the document is
/// parsed, so a definition cannot declare capabilities, such as order submission, that schema
/// version 1 does not know.
/// </para>
/// <para>
/// A definition describes a <em>provider type</em>. Each configured
/// <c>DeclarativeConnectorInstanceConfig</c> is an independently identified <em>provider
/// instance</em> of it with its own credentials, environment and priority.
/// </para>
/// </remarks>
public sealed record DeclarativeConnectorDefinition
{
    /// <summary>Definition schema version. Only <c>1</c> is supported.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>
    /// Stable provider-type identifier (lower-case letters, digits and hyphens). Must not reuse a
    /// built-in Meridian provider family or alias, so a definition cannot impersonate one.
    /// </summary>
    public string? ConnectorId { get; init; }

    /// <summary>Human-readable provider name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Author-maintained version of this definition, retained in acquisition provenance.</summary>
    public string? ConnectorVersion { get; init; }

    /// <summary>Transport. Only <c>rest</c> is supported in schema version 1.</summary>
    public string? Transport { get; init; }

    /// <summary>Absolute HTTPS base address. Requests never leave this host.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>How the instance's secret is presented to the provider.</summary>
    public DeclarativeAuthentication? Authentication { get; init; }

    /// <summary>Request budget and concurrency for this provider.</summary>
    public DeclarativeRateLimit? RateLimit { get; init; }

    /// <summary>Per-request timeout in seconds (1-30). Default 30.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Largest accepted response body in bytes (1 KiB - 32 MiB). Default 8 MiB.</summary>
    public int? MaxResponseBytes { get; init; }

    /// <summary>How Meridian symbols are presented to the provider.</summary>
    public DeclarativeSymbolRules? Symbol { get; init; }

    /// <summary>
    /// The daily historical-bar capability. Optional when <see cref="FxFixings"/> or
    /// <see cref="RateFixings"/> is declared, so a publisher that only fixes rates never becomes a price source.
    /// </summary>
    public DeclarativeHistoricalBarsCapability? HistoricalBars { get; init; }

    /// <summary>
    /// Optional read-only corporate-action capability (cash dividends and splits). Observations
    /// are staged for review in Security Master; they never become accounting records by themselves.
    /// </summary>
    public DeclarativeCorporateActionsCapability? CorporateActions { get; init; }

    /// <summary>
    /// Optional read-only capability: a publisher's reference exchange-rate fixings. They are
    /// observations offered to an operator, never accounting rates by themselves.
    /// </summary>
    public DeclarativeFxFixingsCapability? FxFixings { get; init; }

    /// <summary>
    /// Optional read-only capability: a publisher's interest-rate fixings. They are observations
    /// offered to an operator; recording one as a loan or bond index fixing stays a separate,
    /// permissioned step.
    /// </summary>
    public DeclarativeRateFixingsCapability? RateFixings { get; init; }

    /// <summary>
    /// Identifier of the upstream source this provider redistributes (lower-case letters, digits
    /// and hyphens). Defaults to <see cref="ConnectorId"/>. Observations from providers with the
    /// same lineage count as one source when Meridian counts independent confirmations, so two
    /// instances of one connector, or two resellers of one feed, never confirm each other.
    /// </summary>
    public string? UpstreamLineage { get; init; }
}

/// <summary>Authentication declaration. The secret itself is never part of a definition.</summary>
public sealed record DeclarativeAuthentication
{
    /// <summary><c>none</c>, <c>bearer</c>, <c>header</c> or <c>query</c>.</summary>
    public string? Type { get; init; }

    /// <summary>
    /// Name of the secret the host resolves at construction (for example from
    /// <c>MERIDIAN_CONNECTOR_SECRET__ACME_API_KEY</c>). An instance may override it so two
    /// instances of the same provider use different credentials.
    /// </summary>
    public string? SecretReference { get; init; }

    /// <summary>Header or query-parameter name for <c>header</c> and <c>query</c> authentication.</summary>
    public string? Name { get; init; }
}

/// <summary>Provider request budget.</summary>
public sealed record DeclarativeRateLimit
{
    /// <summary>Requests allowed per window (1-100000). Default 60.</summary>
    public int? Requests { get; init; }

    /// <summary>Window length in seconds (1-86400). Default 60.</summary>
    public int? WindowSeconds { get; init; }

    /// <summary>
    /// <c>credential</c> (default): instances presenting the same secret share one budget.
    /// <c>connector</c>: every instance of this provider shares one budget.
    /// <c>instance</c>: each instance has its own budget.
    /// </summary>
    public string? Scope { get; init; }

    /// <summary>Concurrent in-flight requests across every instance of this provider (1-16). Default 2.</summary>
    public int? MaxConcurrentRequests { get; init; }
}

/// <summary>Symbol presentation rules.</summary>
public sealed record DeclarativeSymbolRules
{
    /// <summary><c>upper</c> (default), <c>lower</c> or <c>preserve</c>.</summary>
    public string? Case { get; init; }
}

/// <summary>Daily historical bars over REST/JSON.</summary>
public sealed record DeclarativeHistoricalBarsCapability
{
    /// <summary>HTTP method. Only <c>GET</c> is supported.</summary>
    public string? Method { get; init; }

    /// <summary>
    /// Path relative to <see cref="DeclarativeConnectorDefinition.BaseUrl"/>, for example
    /// <c>/v1/prices/{{symbol}}</c>. Placeholders: <c>{{symbol}}</c>, <c>{{startDate}}</c>,
    /// <c>{{endDate}}</c>. Substituted values are always URL-encoded.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>Query parameters; values may be literals or placeholders.</summary>
    public Dictionary<string, string>? Query { get; init; }

    /// <summary>Format of <c>{{startDate}}</c> and <c>{{endDate}}</c>. Default <c>yyyy-MM-dd</c>.</summary>
    public string? RequestDateFormat { get; init; }

    /// <summary>
    /// <c>json</c> (default) or <c>csv</c>. With <c>csv</c> each response page is a delimited table
    /// with a header row; <see cref="Fields"/> then name header columns instead of JSON paths,
    /// <see cref="RowsPath"/> and <see cref="Pagination"/> must be omitted, and an empty cell is a
    /// missing value (never zero).
    /// </summary>
    public string? ResponseFormat { get; init; }

    /// <summary>CSV options; only allowed when <see cref="ResponseFormat"/> is <c>csv</c>.</summary>
    public DeclarativeCsvFormat? Csv { get; init; }

    /// <summary>Path to the array of rows, for example <c>$.data</c>. Use <c>$</c> for a top-level array. JSON only.</summary>
    public string? RowsPath { get; init; }

    /// <summary>Row field paths relative to each row (JSON), or header column names (CSV).</summary>
    public DeclarativeBarFieldMap? Fields { get; init; }

    /// <summary>Optional cursor pagination.</summary>
    public DeclarativePagination? Pagination { get; init; }

    /// <summary>Required financial meaning of each row.</summary>
    public DeclarativeBarSemantics? Semantics { get; init; }
}

/// <summary>How a CSV response page is read.</summary>
public sealed record DeclarativeCsvFormat
{
    /// <summary>Field delimiter: <c>,</c> (default), <c>;</c>, <c>|</c> or a tab.</summary>
    public string? Delimiter { get; init; }
}

/// <summary>Where each bar value is found in a row.</summary>
public sealed record DeclarativeBarFieldMap
{
    /// <summary>Session date or timestamp field (required).</summary>
    public string? Date { get; init; }

    /// <summary>Open price field (required).</summary>
    public string? Open { get; init; }

    /// <summary>High price field (required).</summary>
    public string? High { get; init; }

    /// <summary>Low price field (required).</summary>
    public string? Low { get; init; }

    /// <summary>Close price field (required).</summary>
    public string? Close { get; init; }

    /// <summary>Volume field (required; a missing volume is never treated as zero).</summary>
    public string? Volume { get; init; }

    /// <summary>Optional instrument field. When mapped, rows for another instrument are rejected.</summary>
    public string? Symbol { get; init; }

    /// <summary>Optional currency field. When mapped, rows in another currency are rejected.</summary>
    public string? Currency { get; init; }
}

/// <summary>Cursor pagination: the next request repeats the first with one added query parameter.</summary>
public sealed record DeclarativePagination
{
    /// <summary>Only <c>cursor</c> is supported.</summary>
    public string? Type { get; init; }

    /// <summary>Response path of the next cursor. A missing, null or empty value ends pagination.</summary>
    public string? CursorPath { get; init; }

    /// <summary>Query parameter that carries the cursor on the next request.</summary>
    public string? CursorParameter { get; init; }

    /// <summary>Upper bound on pages per request (1-1000). Default 20.</summary>
    public int? MaxPages { get; init; }
}

/// <summary>The declared economic meaning of the rows a capability returns.</summary>
public sealed record DeclarativeBarSemantics
{
    /// <summary>
    /// <c>raw</c>, <c>splitAdjusted</c>, <c>dividendAdjusted</c> or <c>fullyAdjusted</c>. Required:
    /// bars with an unknown price basis are not admitted through a declarative connector.
    /// </summary>
    public string? PriceBasis { get; init; }

    /// <summary>Bar interval. Only <c>daily</c> is supported in schema version 1.</summary>
    public string? Interval { get; init; }

    /// <summary>
    /// <c>sessionDate</c>: the date field is the exchange session date in
    /// <see cref="DeclarativeHistoricalBarsCapability.RowsPath"/> rows, parsed with
    /// <see cref="DateFormat"/>. <c>unixSeconds</c>: the date field is an instant converted to a
    /// session date in <see cref="ExchangeTimeZone"/>.
    /// </summary>
    public string? TimestampMeaning { get; init; }

    /// <summary>Format of a <c>sessionDate</c> value. Default <c>yyyy-MM-dd</c>.</summary>
    public string? DateFormat { get; init; }

    /// <summary>IANA time zone of the exchange; required for <c>unixSeconds</c>.</summary>
    public string? ExchangeTimeZone { get; init; }

    /// <summary>ISO 4217 currency of every price (required).</summary>
    public string? Currency { get; init; }

    /// <summary>Markets covered, for example <c>US</c>.</summary>
    public string[]? Markets { get; init; }
}

/// <summary>Severity-free validation finding: every diagnostic blocks admission of the definition.</summary>
/// <param name="Path">JSON location of the problem, for example <c>historicalBars.fields.close</c>.</param>
/// <param name="Code">Stable machine-readable code.</param>
/// <param name="Message">Actionable explanation.</param>
public sealed record DeclarativeConnectorDiagnostic(string Path, string Code, string Message);

/// <summary>Source-generated serializer for declarative connector documents.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true)]
[JsonSerializable(typeof(DeclarativeConnectorDefinition))]
[JsonSerializable(typeof(DeclarativeCorporateActionsCapability))]
[JsonSerializable(typeof(DeclarativeFxFixingsCapability))]
[JsonSerializable(typeof(DeclarativeRateFixingsCapability))]
internal sealed partial class DeclarativeConnectorJsonContext : JsonSerializerContext;
